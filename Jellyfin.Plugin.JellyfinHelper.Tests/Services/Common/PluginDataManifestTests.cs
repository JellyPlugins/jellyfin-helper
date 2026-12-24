using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Common;

/// <summary>Artifact names and real path ancestry authorize only exact Helper data, never exports, media or foreign keys.</summary>
[Trait("Category", "Security")]
public sealed class PluginDataManifestTests : IDisposable
{
    private static readonly Guid Owner = new("2e177020-34f9-4f13-b32d-005e7c160fe0");
    private readonly string _root = Path.Join(Path.GetTempPath(), "opencode", "manifest-" + Guid.NewGuid().ToString("N"));

    public PluginDataManifestTests() => Directory.CreateDirectory(_root);

    [Theory]
    [InlineData("title-metadata-v1.json", true)]
    [InlineData("title-metadata-v1.tmp", true)]
    [InlineData("title-metadata-v1.{N}.tmp", true)]
    [InlineData("title-metadata-v1.json.{N}.tmp", true)]
    [InlineData("confirmed-completions-v2.json", true)]
    [InlineData("confirmed-completions-v2.json.tmp", true)]
    [InlineData("confirmed-completions-v2.json.{N}.tmp", true)]
    [InlineData("confirmed-completions-v2.tmp", true)]
    [InlineData("confirmed-completions-v2.{N}.tmp", true)]
    [InlineData("confirmed-completions-v2.json.invalid.tmp", false)]
    [InlineData("confirmed-completions-v2.json.{D}.tmp", false)]
    [InlineData("confirmed-completions-v2.json.user-export.json", false)]
    [InlineData("confirmed-completions-v2-foreign.json", false)]
    [InlineData("confirmed-completions-v3.json", false)]
    [InlineData("ml_weights_{N}.json", true)]
    [InlineData("ensemble_state_{N}.json.accepted-model.json", true)]
    [InlineData("ensemble_state_{N}.json.accepted-model.json.history.1.json", true)]
    [InlineData("ensemble_state.json.acceptance-ledger.txt.tmp", true)]
    [InlineData("ensemble_state.json.assessment.json", true)]
    [InlineData("Jellyfin.Plugin.JellyfinHelper.xml", true)]
    [InlineData("ensemble_state_not-a-guid.json.accepted-model.json", false)]
    [InlineData("ensemble_state.json.accepted-model.json.history.2.json", false)]
    [InlineData("ml_weights_{N}.json.user-export.json", false)]
    [InlineData("neural_weights_{N}.json", false)]
    [InlineData("title-metadata-v1.json.invalid.tmp", false)]
    [InlineData("jellyfin-helper-user-export.json", false)]
    [InlineData("jellyfin-helper-cleanup-tracking.json", false)]
    [InlineData("Trakt.xml", false)]
    [InlineData("movie.mkv", false)]
    public void ExactOwnedNamesDoNotTurnSharedPrefixesOrUnrecognizedArchivesIntoDeletionPermission(string template, bool expected)
    {
        ArgumentNullException.ThrowIfNull(template);
        Assert.Equal(expected, PluginDataManifest.IsOwnedFile(Name(template)));
    }

    [Theory]
    [InlineData("keys", "key-{D}.xml", true)]
    [InlineData("keys", "{D}.tmp", true)]
    [InlineData("keys", "{N}.tmp", true)]
    [InlineData("keys", "key-{D}.xml.{N}.tmp", true)]
    [InlineData("keys", "key-not-a-guid.xml", false)]
    [InlineData("keys", "{N}.json", false)]
    [InlineData("jellyfin-helper-playlist-recovery", "{N}.json.tmp", true)]
    [InlineData("jellyfin-helper-playlist-recovery", "{N}.json.pending.{N}.tmp", true)]
    [InlineData("playlist-exposures-v1", "{N}.json.required", true)]
    [InlineData("playlist-exposures-v1", "{N}.json.pruning", true)]
    [InlineData("playlist-exposures-v1", "{N}.json.retired", true)]
    [InlineData("playlist-exposures-v1", "{N}.guard", true)]
    [InlineData("playlist-exposures-v1", "{N}.manual.json", false)]
    [InlineData("playlist-exposures-v1", "invalid.json", false)]
    [InlineData("playlist-exposures-v1", "{D}.json", false)]
    [InlineData("jellyfin-helper-feedback-recovery", ".admission-order", true)]
    [InlineData("jellyfin-helper-feedback-recovery", ".admission-lock", true)]
    [InlineData("jellyfin-helper-request-intents", ".admission-lock", false)]
    [InlineData("simkl-history-v1", "{N}.json", true)]
    [InlineData("simkl-history-v1", "{N}.json.{N}.tmp", true)]
    [InlineData("simkl-history-v1", "export.json", false)]
    public void OwnedDirectorySelectorsRequireTheCorrectGuidAndJournalSuffix(string directory, string template, bool expected)
    {
        ArgumentNullException.ThrowIfNull(template);
        Assert.Equal(expected, PluginDataManifest.IsOwnedDirectoryFile(directory, Name(template)));
    }

    [Fact]
    public void SharedDataOwnershipRejectsForeignKeysMediaAndRelativeOrSiblingPaths()
    {
        Assert.True(PluginDataManifest.IsOwnedDataPath(Path.Join(_root, "title-metadata-v1.json"), _root));
        Assert.True(PluginDataManifest.IsOwnedDataPath(Path.Join(_root, "confirmed-completions-v2.json"), _root));
        Assert.True(PluginDataManifest.IsOwnedDataPath(Path.Join(_root, "jellyfin-helper-feedback-recovery", ".admission-order"), _root));
        Assert.False(PluginDataManifest.IsOwnedDataPath(Path.Join(_root, "keys", Name("key-{D}.xml")), _root));
        Assert.False(PluginDataManifest.IsOwnedDataPath(Path.Join(_root, "movie.mkv"), _root));
        Assert.False(PluginDataManifest.IsOwnedDataPath("title-metadata-v1.json", _root));
        Assert.False(PluginDataManifest.IsOwnedDataPath(Path.Join(_root, "title-metadata-v1.json"), "relative-root"));
        Assert.False(PluginDataManifest.IsUnder(_root, _root));
        Assert.False(PluginDataManifest.IsUnder(Path.Join(_root + "-foreign", "title-metadata-v1.json"), _root));
        Assert.False(PluginDataManifest.IsUnder("relative-file", _root));
        Assert.False(PluginDataManifest.IsUnder(_root, "relative-root"));
        Assert.True(PluginDataManifest.IsUnder(Path.Join(_root, "owned", "future.json"), _root + Path.DirectorySeparatorChar));
    }

    [Fact]
    public void SavedSimklHistoryIsRemovedByDataCleanup()
    {
        Assert.Contains("simkl-history-v1", PluginDataManifest.Directories);
        Assert.True(PluginDataManifest.IsOwnedDataPath(Path.Join(_root, "simkl-history-v1", Name("{N}.json")), _root));
    }

    [Fact]
    public void AncestryAcceptsOnlyAnUnredirectedPathWithinItsActualBoundary()
    {
        var plain = Path.Join(_root, "owned");
        var foreign = Path.Join(_root, "foreign");
        var linked = Path.Join(_root, "redirected");
        Directory.CreateDirectory(plain);
        Directory.CreateDirectory(foreign);
        Assert.True(PluginDataManifest.HasNoReparseParents(Path.Join(plain, "future.json"), _root));
        Assert.True(PluginDataManifest.HasNoReparseParents(plain, _root));
        Assert.False(PluginDataManifest.HasNoReparseParents(Path.Join(plain, "future.json"), foreign));
        DirectoryLinkTestHelper.Create(linked, foreign);
        try
        {
            Assert.False(PluginDataManifest.HasNoReparseParents(linked, _root));
            Assert.False(PluginDataManifest.HasNoReparseParents(Path.Join(linked, "title-metadata-v1.json"), _root));
        }
        finally
        {
            Directory.Delete(linked, recursive: false);
        }
    }

    private static string Name(string template) => template.Replace("{N}", Owner.ToString("N"), StringComparison.Ordinal).Replace("{D}", Owner.ToString("D"), StringComparison.Ordinal);

    public void Dispose() => Directory.Delete(_root, recursive: true);
}
