using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Common;

/// <summary>Real uninstall files, unresolved-owner retention, independent inspection failures and reparse races.</summary>
[Trait("Category", "Security")]
public sealed class PluginDataCleanerTests : IDisposable
{
    private readonly string _root = Path.Join(Path.GetTempPath(), "opencode", "data-cleaner-" + Guid.NewGuid().ToString("N"));
    private readonly List<string> _links = [];

    private string Data => Path.Join(_root, "data");
    private string Plugins => Path.Join(Data, "plugins");
    private string Helper => Path.Join(Plugins, PluginDataManifest.PluginDirectoryName);
    private string Configuration => Path.Join(_root, "configuration", "Jellyfin.Plugin.JellyfinHelper.xml");

    public PluginDataCleanerTests()
    {
        Directory.CreateDirectory(Helper);
        Directory.CreateDirectory(Path.GetDirectoryName(Configuration)!);
        File.WriteAllText(Configuration, "own configuration");
    }

    [Theory]
    [InlineData("unresolved")]
    [InlineData("one-owner")]
    [InlineData("none")]
    public void OnlyTheRecoveryEvidenceOfUnresolvedOwnersSurvivesAnExplicitUninstall(string inventory)
    {
        var retained = Guid.NewGuid();
        var removed = Guid.NewGuid();
        var keep = new List<string>();
        var discard = new List<string>();
        foreach (var directory in new[] { "playlist-exposures-v1", "jellyfin-helper-playlist-recovery" })
        {
            foreach (var owner in new[] { retained, removed })
            {
                var file = Write(Path.Join(Helper, directory, owner.ToString("N") + ".json"), "original evidence");
                (inventory == "unresolved" || (inventory == "one-owner" && owner == retained) ? keep : discard).Add(file);
            }
        }

        var cache = Write(Path.Join(Helper, "title-metadata-v1.json"), "own optional cache");
        var foreignKey = Write(Path.Join(Data, "keys", $"key-{Guid.NewGuid():D}.xml"), "another application's key");
        var export = Write(Path.Join(Helper, "jellyfin-helper-user-export.json"), "user export");
        IReadOnlySet<Guid>? owners = inventory == "unresolved" ? null : new HashSet<Guid>();
        if (inventory == "one-owner") owners = new HashSet<Guid> { retained };
        new PluginDataCleaner(Mock.Of<ILogger>()).Clean(Data, Helper, Configuration, Plugins, owners);

        Assert.All(keep, file => Assert.Equal("original evidence", File.ReadAllText(file)));
        Assert.All(discard, file => Assert.False(File.Exists(file), file));
        Assert.False(File.Exists(cache));
        Assert.False(File.Exists(Configuration));
        Assert.Equal("another application's key", File.ReadAllText(foreignKey));
        Assert.Equal("user export", File.ReadAllText(export));
    }

    [Fact]
    public void ASharedRootInspectionFailureDoesNotStopTheVerifiedPrivateRootOrIndependentConfiguration()
    {
        var legacy = Write(Path.Join(Data, "title-metadata-v1.json"), "uninspectable legacy data");
        var current = Write(Path.Join(Helper, "title-metadata-v1.json"), "owned current data");
        var logger = new Mock<ILogger>();
        var cleaner = new PluginDataCleaner(logger.Object)
        {
            EnumerateFiles = path => path == Data ? throw new IOException("root inventory unavailable") : Directory.EnumerateFiles(path)
        };

        cleaner.Clean(Data, Helper, Configuration, Plugins, new HashSet<Guid>());

        Assert.Equal("uninspectable legacy data", File.ReadAllText(legacy));
        Assert.False(File.Exists(current));
        Assert.False(File.Exists(Configuration));
        Assert.Contains(logger.Invocations, invocation => invocation.Method.Name == "Log");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void UninstallRemovesNativeCompletionJournalAndAtomicTempsFromCurrentAndFallbackRoots(bool hasCurrentRoot)
    {
        var currentPlugins = Path.Join(_root, "current-plugins");
        var current = Path.Join(currentPlugins, PluginDataManifest.PluginDirectoryName);
        var owned = new List<string>();
        var foreign = new List<string>();
        foreach (var root in hasCurrentRoot ? new[] { Data, current, Helper } : new[] { Data, Helper })
        {
            foreach (var name in new[]
            {
                "confirmed-completions-v2.json", "confirmed-completions-v2.json.tmp",
                $"confirmed-completions-v2.json.{Guid.NewGuid():N}.tmp",
                "confirmed-completions-v2.tmp", $"confirmed-completions-v2.{Guid.NewGuid():N}.tmp"
            })
            {
                owned.Add(Write(Path.Join(root, name), "native user/item completion evidence"));
            }

            foreach (var name in new[]
            {
                "confirmed-completions-v2.json.invalid.tmp", "confirmed-completions-v2-foreign.json",
                "confirmed-completions-v2.json.user-export.json", "confirmed-completions-v3.json", "movie.mkv"
            })
            {
                foreign.Add(Write(Path.Join(root, name), "foreign data"));
            }
        }

        var untrusted = Write(Path.Join(_root, "untrusted", "confirmed-completions-v2.json"), "foreign data");
        var cleaner = new PluginDataCleaner(Mock.Of<ILogger>());
        cleaner.Clean(Data, hasCurrentRoot ? current : null, Configuration, currentPlugins, new HashSet<Guid>());
        cleaner.Clean(Data, Path.GetDirectoryName(untrusted), null, currentPlugins, new HashSet<Guid>());

        Assert.All(owned, file => Assert.False(File.Exists(file), file));
        Assert.All(foreign.Append(untrusted), file => Assert.Equal("foreign data", File.ReadAllText(file)));
    }

    [Fact]
    public void EmptyPrivateRootsAreRemovedButSharedRootsAndForeignConfigurationAreNeverRemoved()
    {
        var foreign = Write(Path.Join(Path.GetDirectoryName(Configuration)!, "Trakt.xml"), "official Trakt tokens");
        new PluginDataCleaner(Mock.Of<ILogger>()).Clean(Data, Helper, foreign, Plugins, new HashSet<Guid>());
        Assert.False(Directory.Exists(Helper));
        Assert.True(Directory.Exists(Data));
        Assert.True(Directory.Exists(Plugins));
        Assert.Equal("official Trakt tokens", File.ReadAllText(foreign));
        Assert.True(File.Exists(Configuration));
    }

    [Fact]
    public void RedirectedPrivateRootsCannotAuthorizeDeletingTheTargetsExactHelperFilenames()
    {
        var target = Path.Join(_root, "foreign-application");
        var file = Write(Path.Join(target, "title-metadata-v1.json"), "foreign application's data");
        var native = Write(Path.Join(target, "confirmed-completions-v2.json"), "foreign completion evidence");
        Directory.Delete(Helper, recursive: false);
        DirectoryLinkTestHelper.Create(Helper, target);
        _links.Add(Helper);

        new PluginDataCleaner(Mock.Of<ILogger>()).Clean(Data, Helper, Configuration, Plugins, new HashSet<Guid>());

        Assert.Equal("foreign application's data", File.ReadAllText(file));
        Assert.Equal("foreign completion evidence", File.ReadAllText(native));
        Assert.True(Directory.Exists(Helper));
        Assert.False(File.Exists(Configuration));
    }

    [Fact]
    public void ADirectoryRedirectedDuringEnumerationStillCannotDeleteTheForeignKey()
    {
        var keys = Path.Join(Helper, "keys");
        Directory.CreateDirectory(keys);
        var foreign = Write(Path.Join(_root, "foreign-ring", $"key-{Guid.NewGuid():D}.xml"), "foreign encryption key");
        var other = Write(Path.Join(Helper, "jellyfin-helper-discovery-dismissals", Guid.NewGuid().ToString("N") + ".json"), "independent owned data");
        var redirected = false;
        var cleaner = new PluginDataCleaner(Mock.Of<ILogger>())
        {
            EnumerateFiles = path =>
            {
                if (path == keys && !redirected)
                {
                    Directory.Delete(keys, recursive: false);
                    DirectoryLinkTestHelper.Create(keys, Path.GetDirectoryName(foreign)!);
                    _links.Add(keys);
                    redirected = true;
                }

                return Directory.EnumerateFiles(path);
            }
        };

        cleaner.Clean(Data, Helper, Configuration, Plugins, new HashSet<Guid>());

        Assert.True(redirected);
        Assert.Equal("foreign encryption key", File.ReadAllText(foreign));
        Assert.False(File.Exists(other));
        Assert.True(Directory.Exists(keys));
    }

    private static string Write(string path, string contents)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, contents);
        return path;
    }

    public void Dispose()
    {
        foreach (var link in _links)
        {
            if (Directory.Exists(link)) Directory.Delete(link, recursive: false);
        }

        Directory.Delete(_root, recursive: true);
    }
}
