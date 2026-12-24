using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Common;

/// <summary>Exact owned data artifacts across legacy DataPath and current plugin/fallback roots; never media, backups or another plugin's tokens.</summary>
internal static class PluginDataManifest
{
    internal const string PluginDirectoryName = "Jellyfin.Plugin.JellyfinHelper";
    private static readonly string[] ModelPrefixes = ["ml_weights_", "ensemble_state_"];
    private static readonly string[] ModelSuffixes = [".accepted-model.json.history.0.json", ".accepted-model.json.history.1.json", ".accepted-model.json", ".assessment.json", ".acceptance-ledger.txt"];
    private static readonly HashSet<string> Files = new(StringComparer.Ordinal)
    {
        "jellyfin-helper-statistics-latest.json", "jellyfin-helper-recommendations-latest.json", "jellyfin-helper-useractivity-latest.json",
        "jellyfin-helper-growth-timeline.json", "jellyfin-helper-growth-baseline.json",
        "ml_weights.json", "neural_weights.json", "ensemble_state.json", "jellyfin-helper-batch-generation.txt",
        "title-metadata-v1.json", "recommendation-choice-history-v1.json", "training-observation-identities.json", "training-observation-identities.json.required",
        "jellyfin-helper-discovery-results.json", "jellyfin-helper-discovery-feedback.json", "confirmed-completions-v2.json"
    };

    internal static IReadOnlyList<string> Directories { get; } =
    [
        "keys", "playlist-exposures-v1", "jellyfin-helper-playlist-recovery", "jellyfin-helper-discovery-dismissals",
        "jellyfin-helper-feedback-recovery", "jellyfin-helper-request-intents", "jellyfin-helper-deferred-request-intents",
        "simkl-history-v1"
    ];

    internal static bool IsPlaylistEvidenceDirectory(string name)
        => name is "playlist-exposures-v1" or "jellyfin-helper-playlist-recovery";

    internal static bool IsOwnedFile(string name)
    {
        var original = name;
        if (name.EndsWith(".tmp", StringComparison.Ordinal))
        {
            name = name[..^4];
            var split = name.LastIndexOf('.');
            if (split > 0 && Guid.TryParseExact(name[(split + 1)..], "N", out _))
            {
                name = name[..split];
            }

            if (Files.Contains(name + ".json"))
            {
                return true; // Legacy atomic names omitted the .json suffix.
            }
        }

        if (Files.Contains(name) || IsPerUserModel(name))
        {
            return true;
        }

        var suffix = ModelSuffixes.FirstOrDefault(ending => name.EndsWith(ending, StringComparison.Ordinal));
        if (suffix is not null)
        {
            var state = name[..^suffix.Length];
            return state == "ensemble_state.json" || (state.StartsWith("ensemble_state_", StringComparison.Ordinal) && IsPerUserModel(state));
        }

        return original == "Jellyfin.Plugin.JellyfinHelper.xml";
    }

    internal static bool IsOwnedDirectoryFile(string directory, string name)
    {
        if (name.EndsWith(".tmp", StringComparison.Ordinal))
        {
            if (AtomicOriginal(name) is { } original)
            {
                return IsOwnedDirectoryFile(directory, original);
            }

            var stem = name[..^4];
            if (directory == "keys" && (Guid.TryParseExact(stem, "N", out _) || Guid.TryParseExact(stem, "D", out _)))
            {
                return true;
            }
        }

        if (directory == "keys")
        {
            return name.StartsWith("key-", StringComparison.Ordinal) && name.EndsWith(".xml", StringComparison.Ordinal)
                && Guid.TryParseExact(name[4..^4], "D", out _);
        }

        if (directory == "jellyfin-helper-feedback-recovery" && name is ".admission-order" or ".admission-lock")
        {
            return true;
        }

        return IsOwnedJournalFile(name);
    }

    private static string? AtomicOriginal(string name)
    {
        var stem = name[..^4];
        var split = stem.LastIndexOf('.');
        return split > 0 && Guid.TryParseExact(stem[(split + 1)..], "N", out _) ? stem[..split] : null;
    }

    private static bool IsOwnedJournalFile(string name)
    {
        var split = name.IndexOf('.', StringComparison.Ordinal);
        if (split != 32 || !Guid.TryParseExact(name[..split], "N", out _))
        {
            return false;
        }

        var suffix = name[split..];
        if (suffix.EndsWith(".tmp", StringComparison.Ordinal))
        {
            suffix = suffix[..^4];
            var atomic = suffix.LastIndexOf('.');
            if (atomic > 0 && Guid.TryParseExact(suffix[(atomic + 1)..], "N", out _))
            {
                suffix = suffix[..atomic];
            }
        }

        return suffix is ".json" or ".guard" or ".json.pending" or ".json.required" or ".json.pruning" or ".json.retired";
    }

    internal static bool IsOwnedDataPath(string path, string root)
    {
        if (!Path.IsPathFullyQualified(path) || !Path.IsPathFullyQualified(root))
        {
            return false;
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var parent = Path.GetDirectoryName(Path.GetFullPath(path));
        return (string.Equals(Path.TrimEndingDirectorySeparator(parent ?? string.Empty), Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), comparison)
                && IsOwnedFile(Path.GetFileName(path)))
            || Directories.Any(directory => directory != "keys" && IsUnder(path, Path.Join(root, directory)));
    }

    internal static bool IsUnder(string path, string root)
    {
        if (!Path.IsPathFullyQualified(path) || !Path.IsPathFullyQualified(root))
        {
            return false;
        }

        var normalized = Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)) + Path.DirectorySeparatorChar;
        return Path.GetFullPath(path).StartsWith(normalized, OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal);
    }

    internal static bool HasNoReparseParents(string path, string boundary)
    {
        var current = Directory.Exists(path) ? new DirectoryInfo(path) : new DirectoryInfo(Path.GetDirectoryName(path)!);
        var end = Path.TrimEndingDirectorySeparator(Path.GetFullPath(boundary));
        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        while (current is not null)
        {
            if (current.Exists && ((current.Attributes & FileAttributes.ReparsePoint) != 0 || current.LinkTarget is not null))
            {
                return false;
            }

            if (string.Equals(Path.TrimEndingDirectorySeparator(current.FullName), end, comparison))
            {
                return true;
            }

            current = current.Parent;
        }

        return false;
    }

    private static bool IsPerUserModel(string name)
        => ModelPrefixes.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal) && name.EndsWith(".json", StringComparison.Ordinal)
            && name.Length == prefix.Length + 32 + 5 && Guid.TryParseExact(name.Substring(prefix.Length, 32), "N", out _));
}
