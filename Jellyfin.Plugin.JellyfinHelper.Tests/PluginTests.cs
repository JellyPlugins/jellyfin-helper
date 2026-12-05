using System.Text.RegularExpressions;
using Jellyfin.Plugin.JellyfinHelper.Api;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Playlist;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures;
using MediaBrowser.Common;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests;

/// <summary>
///     Tests for plugin startup and cleanup of plugin data and recommendation playlists during uninstall.
/// </summary>
[Collection("ConfigOverride")]
public sealed class PluginTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _webPath;
    private readonly string _dataPath;

    public PluginTests()
    {
        _tempRoot = Path.Join(Path.GetTempPath(), "JellyfinHelperPluginTests_" + Guid.NewGuid().ToString("N"));
        _webPath = Path.Join(_tempRoot, "web");
        _dataPath = Path.Join(_tempRoot, "data");
        Directory.CreateDirectory(_webPath);
        Directory.CreateDirectory(_dataPath);
    }

    public void Dispose()
    {
        ControllerTestFactory.TeardownPluginInstance();
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch (IOException)
        {
            // Best-effort cleanup.
        }
    }

    private Plugin CreatePlugin(string? pluginsPath = null)
    {
        // TestMockFactory sets DataPath, PluginConfigurationsPath, PluginsPath, LogDirectoryPath and ConfigurationDirectoryPath.
        var appPathsMock = TestMockFactory.CreateAppPaths(dataPath: _dataPath, configPath: _dataPath);
        appPathsMock.Setup(p => p.WebPath).Returns(_webPath);
        if (pluginsPath is not null) appPathsMock.Setup(p => p.PluginsPath).Returns(pluginsPath);

        var xmlSerializerMock = new Mock<IXmlSerializer>();
        var loggerMock = new Mock<ILogger<Plugin>>();
        loggerMock.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);

        return new Plugin(appPathsMock.Object, xmlSerializerMock.Object, loggerMock.Object);
    }

    [Fact]
    public void Ctor_SetsInstanceStatic()
    {
        var plugin = CreatePlugin();
        Assert.Same(plugin, Plugin.Instance);
    }

    [Fact]
    public void Ctor_ExposesNameAndDescription()
    {
        var plugin = CreatePlugin();
        Assert.Equal("Jellyfin Helper", plugin.Name);
        Assert.False(string.IsNullOrWhiteSpace(plugin.Description));
        Assert.Equal(Guid.Parse("0c737645-5cbb-4bd8-80c7-d377b560aaa4"), plugin.Id);
    }

    [Fact]
    public void GetPages_ReturnsSingleMainMenuEntry()
    {
        // A single PluginPageInfo must be registered. Duplicates would surface as
        // a doubled menu entry in Jellyfin's sidebar; a wrong name would break the URL routing.
        var plugin = CreatePlugin();
        var pages = plugin.GetPages().ToList();
        var page = Assert.Single(pages);

        Assert.Equal("Jellyfin Helper", page.Name);
        Assert.Equal("Jellyfin Helper", page.DisplayName);
        Assert.True(page.EnableInMainMenu);
        Assert.Equal("handyman", page.MenuIcon);
        Assert.EndsWith(".PluginPages.configPage.html", page.EmbeddedResourcePath, StringComparison.Ordinal);
    }

    [Fact]
    public void StartupAndUninstall_DoNotModifyWebFiles()
    {
        var indexPath = Path.Join(_webPath, "index.html");
        const string html = "<html><body>Jellyfin</body></html>";
        File.WriteAllText(indexPath, html);
        var temporaryFile = Path.Join(_webPath, "index.html." + Guid.NewGuid().ToString("N") + ".tmp");
        File.WriteAllText(temporaryFile, "web file");

        var plugin = CreatePlugin();

        Assert.Equal(html, File.ReadAllText(indexPath));
        Assert.Equal("web file", File.ReadAllText(temporaryFile));

        plugin.OnUninstalling();

        Assert.Equal(html, File.ReadAllText(indexPath));
        Assert.Equal("web file", File.ReadAllText(temporaryFile));
    }

    [Fact]
    public void UninstallCannotCleanArtifactsWhenAnExistingWriterDoesNotDrainWithinItsBoundedWait()
    {
        var plugin = CreatePlugin();
        var cache = Path.Join(plugin.DataFolderPath, "title-metadata-v1.json");
        Directory.CreateDirectory(plugin.DataFolderPath);
        File.WriteAllText(cache, "original data still owned by a writer");
        File.WriteAllText(plugin.ConfigurationFilePath, "original configuration");
        using var writer = Assert.IsType<IDisposable>(plugin.EnterDataMutation(cache), exactMatch: false);

        plugin.OnUninstalling();

        Assert.Equal("original data still owned by a writer", File.ReadAllText(cache));
        Assert.Equal("original configuration", File.ReadAllText(plugin.ConfigurationFilePath));
        using (var nested = plugin.EnterDataMutation(cache))
        {
            Assert.NotNull(nested);
            AtomicFile.WriteAllText(cache, "admitted writer completed its nested write");
        }

        Assert.Equal("admitted writer completed its nested write", File.ReadAllText(cache));
        Assert.False(plugin.DataLifecycle.CloseAndDrainAsync().IsCompleted);
        writer.Dispose();
        Assert.True(plugin.DataLifecycle.CloseAndDrainAsync().IsCompleted);
    }

    [Fact]
    public void OnUninstalling_InvalidatesRateLimitAndReconcileKeys()
    {
        var plugin = CreatePlugin();
        var userId = Guid.NewGuid();
        var rateLimitKey = UserDiscoveryController.BuildRateLimitKey(userId);
        var reconcileKey = UserDiscoveryController.BuildReconcileKey(userId);

        plugin.OnUninstalling();

        Assert.NotEqual(rateLimitKey, UserDiscoveryController.BuildRateLimitKey(userId));
        Assert.NotEqual(reconcileKey, UserDiscoveryController.BuildReconcileKey(userId));
    }

    // ReportClampedConfigValues - the "clamped hand-edited XML" warning path

    [Fact]
    public void Ctor_WithClampedConfigValues_LogsWarningPerReport()
    {
        // An operator who hand-edits the XML config to an out-of-range value (e.g. MaxRecommendationsPerUser=999) gets that value silently narrowed by the property setter.
        var config = new global::Jellyfin.Plugin.JellyfinHelper.Configuration.PluginConfiguration
        {
            MaxRecommendationsPerUser = 999, // clamped down to 100
            EnsembleAlphaMin = 2.5,          // clamped down to 1.0
        };

        var appPathsMock = TestMockFactory.CreateAppPaths(dataPath: _dataPath, configPath: _dataPath);
        appPathsMock.Setup(p => p.WebPath).Returns(_webPath);
        var xmlSerializerMock = new Mock<IXmlSerializer>();
        var loggerMock = new Mock<ILogger<Plugin>>();
        loggerMock.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);

        // Track LogWarning calls
        var warningCount = 0;
        loggerMock
            .Setup(l => l.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.IsAny<It.IsAnyType>(),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()))
            .Callback(() => warningCount++);

        // Trick: build the plugin, then set Configuration via reflection, then re-run ReportClampedConfigValues indirectly by pulling the private method.
        var plugin = new Plugin(appPathsMock.Object, xmlSerializerMock.Object, loggerMock.Object);
        var configProperty = typeof(MediaBrowser.Common.Plugins.BasePlugin<global::Jellyfin.Plugin.JellyfinHelper.Configuration.PluginConfiguration>)
            .GetProperty("Configuration");
        Assert.NotNull(configProperty);
        configProperty!.SetValue(plugin, config);

        // Now invoke the private ReportClampedConfigValues to exercise the count>0 branch.
        var method = typeof(Plugin).GetMethod(
            "ReportClampedConfigValues",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(method);
        warningCount = 0;
        method!.Invoke(plugin, []);

        // 2 clamped values + 1 NormalizeAlphaRange swap (clamped alphaMin=1.0 > default alphaMax=0.75).
        Assert.Equal(3, warningCount);
    }

    [Fact]
    public void Ctor_WithNoClampedValues_DoesNotLogClampWarning()
    {
        // The fast-return path when DrainClampReports returns an empty list must not log ANY clamp warnings. Regressions to "always log" would spam the log on every startup and hide real problems.
        var config = new global::Jellyfin.Plugin.JellyfinHelper.Configuration.PluginConfiguration
        {
            MaxRecommendationsPerUser = 20,   // within range, no clamp
            EnsembleAlphaMin = 0.3,           // default, no clamp
        };

        var appPathsMock = TestMockFactory.CreateAppPaths(dataPath: _dataPath, configPath: _dataPath);
        appPathsMock.Setup(p => p.WebPath).Returns(_webPath);
        var xmlSerializerMock = new Mock<IXmlSerializer>();
        var loggerMock = new Mock<ILogger<Plugin>>();
        loggerMock.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);

        var clampWarnings = 0;
        loggerMock
            .Setup(l => l.Log(
                LogLevel.Warning,
                It.IsAny<EventId>(),
                It.Is<It.IsAnyType>((v, _) => v!.ToString()!.Contains("was outside its accepted range", StringComparison.Ordinal)),
                It.IsAny<Exception?>(),
                It.IsAny<Func<It.IsAnyType, Exception?, string>>()))
            .Callback(() => clampWarnings++);

        var plugin = new Plugin(appPathsMock.Object, xmlSerializerMock.Object, loggerMock.Object);
        var configProperty = typeof(MediaBrowser.Common.Plugins.BasePlugin<global::Jellyfin.Plugin.JellyfinHelper.Configuration.PluginConfiguration>)
            .GetProperty("Configuration");
        configProperty!.SetValue(plugin, config);

        var method = typeof(Plugin).GetMethod(
            "ReportClampedConfigValues",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        clampWarnings = 0;
        method!.Invoke(plugin, []);

        Assert.Equal(0, clampWarnings);
    }

    [Fact]
    public void OnUninstalling_DeletesJellyfinHelperJsonFiles()
    {
        var dataFile1 = Path.Join(_dataPath, "jellyfin-helper-statistics-latest.json");
        var dataFile2 = Path.Join(_dataPath, "jellyfin-helper-recommendations-latest.json");
        var tmpLeftover = Path.Join(_dataPath, "jellyfin-helper-growth-timeline.tmp");
        File.WriteAllText(dataFile1, "{}");
        File.WriteAllText(dataFile2, "{}");
        File.WriteAllText(tmpLeftover, string.Empty);

        var plugin = CreatePlugin();
        plugin.OnUninstalling();

        Assert.False(File.Exists(dataFile1));
        Assert.False(File.Exists(dataFile2));
        Assert.False(File.Exists(tmpLeftover));
    }

    [Fact]
    public void OnUninstalling_DeletesUnprefixedMlAndStateArtifacts()
    {
        // Regression: CleanupDataFiles' "jellyfin-helper-*" + .json/.tmp glob does NOT match the recommendation ML/state artifacts, which are written to DataPath either without the prefix (ml_weights.json, neural_weights.json, ensemble_state.json - see PluginServiceRegistrator) or with.
        var mlWeights = Path.Join(_dataPath, "ml_weights.json");
        var neuralWeights = Path.Join(_dataPath, "neural_weights.json");
        var ensembleState = Path.Join(_dataPath, "ensemble_state.json");
        var batchGeneration = Path.Join(_dataPath, "jellyfin-helper-batch-generation.txt");
        var prefixedCache = Path.Join(_dataPath, "jellyfin-helper-recommendations-latest.json");
        File.WriteAllText(mlWeights, "{}");
        File.WriteAllText(neuralWeights, "{}");
        File.WriteAllText(ensembleState, "{}");
        File.WriteAllText(batchGeneration, "3");
        File.WriteAllText(prefixedCache, "{}");

        var plugin = CreatePlugin();
        plugin.OnUninstalling();

        Assert.False(File.Exists(mlWeights), "ml_weights.json must be removed on uninstall");
        Assert.False(File.Exists(neuralWeights), "neural_weights.json must be removed on uninstall");
        Assert.False(File.Exists(ensembleState), "ensemble_state.json must be removed on uninstall");
        Assert.False(File.Exists(batchGeneration), "batch-generation counter must be removed on uninstall");
        Assert.False(File.Exists(prefixedCache));
    }

    [Fact]
    public void OnUninstalling_SparseUnprefixedArtifacts_DoesNotDeleteDirectoriesOrUnrelatedFiles()
    {
        var weights = Path.Join(_dataPath, "ml_weights.json");
        var directory = Path.Join(_dataPath, "ensemble_state.json");
        var unrelated = Path.Join(_dataPath, "unrelated.json");
        File.WriteAllText(weights, "{}");
        File.WriteAllText(unrelated, "{}");
        Directory.CreateDirectory(directory);

        CreatePlugin().OnUninstalling();

        Assert.False(File.Exists(weights));
        Assert.False(File.Exists(Path.Join(_dataPath, "neural_weights.json")));
        Assert.True(Directory.Exists(directory));
        Assert.True(File.Exists(unrelated));
    }

    [Fact]
    public void OnUninstalling_DeletesPerUserRecommendationModelFiles()
    {
        // One pair of id-suffixed files per user with a trained per-user model. Uninstall must sweep all of
        // them, matched on the exact 32-hex id shape this plugin writes.
        var userA = Guid.NewGuid().ToString("N");
        var userB = Guid.NewGuid().ToString("N");
        var weightsA = Path.Join(_dataPath, $"ml_weights_{userA}.json");
        var stateA = Path.Join(_dataPath, $"ensemble_state_{userA}.json");
        var weightsB = Path.Join(_dataPath, $"ml_weights_{userB}.json");
        var stateB = Path.Join(_dataPath, $"ensemble_state_{userB}.json");
        foreach (var f in new[] { weightsA, stateA, weightsB, stateB })
        {
            File.WriteAllText(f, "{}");
        }

        var plugin = CreatePlugin();
        plugin.OnUninstalling();

        Assert.False(File.Exists(weightsA), "per-user ml_weights must be removed on uninstall");
        Assert.False(File.Exists(stateA), "per-user ensemble_state must be removed on uninstall");
        Assert.False(File.Exists(weightsB));
        Assert.False(File.Exists(stateB));
    }

    [Fact]
    public void OnUninstalling_PreservesFilesThatOnlyShareThePerUserStem()
    {
        // A user-made file that happens to share the ml_weights_ / ensemble_state_ stem but does not carry the
        // 32-hex id suffix is not something this plugin wrote, so uninstall must leave it in place.
        var backup = Path.Join(_dataPath, "ml_weights_backup.json");
        var notes = Path.Join(_dataPath, "ensemble_state_notes.json");
        // A genuine per-user file alongside them, to prove the sweep still runs.
        var realPerUser = Path.Join(_dataPath, $"ml_weights_{Guid.NewGuid():N}.json");
        File.WriteAllText(backup, "{}");
        File.WriteAllText(notes, "{}");
        File.WriteAllText(realPerUser, "{}");

        var plugin = CreatePlugin();
        plugin.OnUninstalling();

        Assert.True(File.Exists(backup), "a file that only shares the stem must be preserved");
        Assert.True(File.Exists(notes), "a file that only shares the stem must be preserved");
        Assert.False(File.Exists(realPerUser), "the id-suffixed per-user file must still be removed");
    }

    [Fact]
    public void OnUninstalling_PreservesUnrelatedFilesInDataPath()
    {
        // A wildcard change to "jellyfin-*" or "*.json" would nuke unrelated files.
        var pluginFile = Path.Join(_dataPath, "jellyfin-helper-statistics-latest.json");
        var unrelated1 = Path.Join(_dataPath, "jellyfin.db");
        var unrelated2 = Path.Join(_dataPath, "some-other-plugin-data.json");
        var unrelated3 = Path.Join(_dataPath, "jellyfin-helper-something.log"); // wrong extension
        File.WriteAllText(pluginFile, "{}");
        File.WriteAllText(unrelated1, "db");
        File.WriteAllText(unrelated2, "{}");
        File.WriteAllText(unrelated3, "log");

        var plugin = CreatePlugin();
        plugin.OnUninstalling();

        Assert.False(File.Exists(pluginFile));
        Assert.True(File.Exists(unrelated1));
        Assert.True(File.Exists(unrelated2));
        // The .log file matches "jellyfin-helper-*" but must be preserved by the extension guard.
        Assert.True(File.Exists(unrelated3));
    }

    [Fact]
    public void OnUninstalling_MissingDataDirectory_DoesNotThrow()
    {
        Directory.Delete(_dataPath, recursive: true);

        var plugin = CreatePlugin();
        var ex = Record.Exception(() => plugin.OnUninstalling());
        Assert.Null(ex);
    }

    [Fact]
    public void OnUninstalling_PreservesNameOnlyPlaylistFoldersWithoutNativeOwnershipProof()
    {
        var playlistsRoot = Path.Join(_dataPath, "playlists");
        Directory.CreateDirectory(playlistsRoot);
        var managed = Path.Join(playlistsRoot, RecommendationPlaylistService.PlaylistNamePrefix + " for Alice");
        var userOwned = Path.Join(playlistsRoot, "My Awesome Playlist");
        Directory.CreateDirectory(managed);
        Directory.CreateDirectory(userOwned);
        File.WriteAllText(Path.Join(managed, "playlist.xml"), "<x/>");
        File.WriteAllText(Path.Join(userOwned, "playlist.xml"), "<x/>");

        var plugin = CreatePlugin();
        plugin.OnUninstalling();

        Assert.True(Directory.Exists(managed));
        Assert.True(Directory.Exists(userOwned));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnUninstalling_CleansCurrentFallbackAndLegacyArtifactsButPreservesForeignDataAndHistoryDuringNormalOperation(bool separatePluginsRoot)
    {
        var plugin = CreatePlugin(separatePluginsRoot ? Path.Join(_tempRoot, "plugin-installation") : null);
        var roots = new[] { _dataPath, plugin.DataFolderPath, Path.Join(_dataPath, "plugins", PluginDataManifest.PluginDirectoryName) }.Distinct().ToArray();
        var files = new List<string>();
        var foreign = new List<string>();
        foreach (var root in roots)
        {
            SeedUninstallArtifacts(root, files, foreign);
        }

        var official = Path.Join(_dataPath, "Trakt.xml");
        File.WriteAllText(official, "foreign tokens");
        Assert.All(files, file => Assert.True(File.Exists(file))); // No normal-operation retention was introduced.
        plugin.OnUninstalling();
        Assert.All(files, file => Assert.False(File.Exists(file), file));
        Assert.All(foreign, file => Assert.True(File.Exists(file), file));
        Assert.Equal("foreign tokens", File.ReadAllText(official));
    }

    private void SeedUninstallArtifacts(string root, List<string> owned, List<string> foreign)
    {
        Directory.CreateDirectory(root);
        foreach (var name in new[]
        {
            "title-metadata-v1.json", "recommendation-choice-history-v1.json", "training-observation-identities.json", "training-observation-identities.json.required",
            "jellyfin-helper-growth-timeline.json", "jellyfin-helper-growth-baseline.json", "jellyfin-helper-discovery-feedback.json",
            "ensemble_state.json.accepted-model.json", "ensemble_state.json.accepted-model.json.history.0.json",
            "ensemble_state.json.assessment.json", "ensemble_state.json.acceptance-ledger.txt",
            $"ensemble_state_{Guid.NewGuid():N}.json.accepted-model.json.history.1.json", $"title-metadata-v1.json.{Guid.NewGuid():N}.tmp"
        })
        {
            var path = Path.Join(root, name);
            File.WriteAllText(path, "owned historical data");
            owned.Add(path);
        }

        foreach (var directory in PluginDataManifest.Directories) SeedRecoveryDirectory(root, directory, owned, foreign);
        foreach (var name in new[] { "jellyfin-helper-user-export.json", "jellyfin-helper-cleanup-tracking.json" })
        {
            var path = Path.Join(root, name);
            File.WriteAllText(path, "preserve");
            foreign.Add(path);
        }
    }

    private void SeedRecoveryDirectory(string root, string directory, List<string> owned, List<string> foreign)
    {
        var path = Path.Join(root, directory);
        Directory.CreateDirectory(path);
        var name = directory == "keys" ? $"key-{Guid.NewGuid():D}.xml" : $"{Guid.NewGuid():N}.json";
        var data = Path.Join(path, name);
        File.WriteAllText(data, "owned recovery/key data");
        var temporary = Path.Join(path, directory == "keys" ? $"{Guid.NewGuid():D}.tmp" : $"{Guid.NewGuid():N}.json.{Guid.NewGuid():N}.tmp");
        File.WriteAllText(temporary, "owned atomic remainder");
        var retained = PluginDataManifest.IsPlaylistEvidenceDirectory(directory) || (root == _dataPath && directory == "keys");
        var destinations = retained ? foreign : owned;
        destinations.Add(data);
        destinations.Add(temporary);
        var manual = Path.Join(path, "manual-note.txt");
        File.WriteAllText(manual, "preserve");
        foreign.Add(manual);
    }

    [Theory]
    [InlineData("training-observation-identities.json.required")]
    [InlineData("jellyfin-helper-feedback-recovery/.admission-order")]
    [InlineData("jellyfin-helper-request-intents/00000000000000000000000000000001.json")]
    public async Task UninstallClosesLegacyJournalAndRequiredMarkerWritesBeforeTheyCreateDirectories(string relativePath)
    {
        var plugin = CreatePlugin();
        var path = Path.Join(_dataPath, relativePath);
        using (var mutation = Assert.IsType<IDisposable>(plugin.EnterDataMutation(path), exactMatch: false))
        {
            Assert.False(plugin.DataLifecycle.CloseAndDrainAsync().IsCompleted);
        }

        await plugin.DataLifecycle.CloseAndDrainAsync().WaitAsync(TestContext.Current.CancellationToken);
        Assert.Throws<IOException>(() => AtomicFile.WriteAllText(path, "late original"));
        Assert.False(File.Exists(path));
        Assert.False(Directory.Exists(Path.Join(_dataPath, "jellyfin-helper-feedback-recovery")));
    }

    [Fact]
    public void UninstallClosesNativeConfigurationSerializationAndPreservesOtherPluginTokens()
    {
        var paths = TestMockFactory.CreateAppPaths(_dataPath, _dataPath);
        var serializer = new Mock<IXmlSerializer>();
        var config = new global::Jellyfin.Plugin.JellyfinHelper.Configuration.PluginConfiguration();
        serializer.Setup(value => value.DeserializeFromFile(It.IsAny<Type>(), It.IsAny<string>())).Returns(config);
        serializer.Setup(value => value.SerializeToFile(It.IsAny<object>(), It.IsAny<string>())).Callback<object, string>((_, path) => File.WriteAllText(path, "owned configuration"));
        var plugin = new Plugin(paths.Object, serializer.Object, Mock.Of<ILogger<Plugin>>());
        var official = Path.Join(_dataPath, "Trakt.xml");
        File.WriteAllText(official, "official tokens");
        plugin.SaveConfiguration(config);
        Assert.True(File.Exists(plugin.ConfigurationFilePath));
        plugin.OnUninstalling();
        Assert.False(File.Exists(plugin.ConfigurationFilePath));
        Assert.Throws<IOException>(() => plugin.SaveConfiguration(config));
        Assert.Throws<IOException>(() => plugin.UpdateConfiguration(config));
        serializer.Verify(value => value.SerializeToFile(It.IsAny<object>(), It.IsAny<string>()), Times.Once);
        Assert.Equal("official tokens", File.ReadAllText(official));
    }

    [Theory]
    [InlineData("learned")]
    [InlineData("neural")]
    [InlineData("ensemble")]
    [InlineData("discovery")]
    public void LateModelAndDiscoveryPersistenceCannotResurrectUninstalledPluginDirectories(string writer)
    {
        var plugin = CreatePlugin();
        var root = plugin.DataFolderPath;
        var learned = new LearnedScoringStrategy(Path.Join(root, "ml_weights.json"));
        using var neural = new NeuralScoringStrategy(Path.Join(root, "neural_weights.json"));
        var ensemble = new EnsembleScoringStrategy(learned, new HeuristicScoringStrategy(genrePenaltyFloor: 1.0), neural, Path.Join(root, "ensemble_state.json"));
        using var discovery = new DiscoveryCacheService(Mock.Of<IPluginLogService>(), Mock.Of<ILogger<DiscoveryCacheService>>(), Path.Join(root, "jellyfin-helper-discovery-results.json"));
        plugin.OnUninstalling();
        if (writer == "discovery")
        {
            Assert.False(discovery.Save([]));
        }
        else
        {
            object strategy = writer switch { "learned" => learned, "neural" => neural, _ => ensemble };
            var method = strategy.GetType().GetMethod(writer == "ensemble" ? "TrySaveState" : "TrySaveWeights", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
            Assert.NotNull(method);
            Assert.Null(Record.Exception(() => method.Invoke(strategy, null)));
        }

        Assert.False(Directory.Exists(root));
    }

    [Fact]
    public void NativeHostConstructorResolvesPlaylistInventoryAfterWriteDrainAndBeforeArtifactCleanup()
    {
        var path = Path.Join(_dataPath, "title-metadata-v1.json");
        File.WriteAllText(path, "owned metadata");
        bool? inventorySawMetadata = null;
        Exception? lateWriteError = null;
        var library = new Mock<ILibraryManager>();
        library.Setup(value => value.GetItemList(It.IsAny<InternalItemsQuery>())).Callback(() =>
        {
            inventorySawMetadata = File.Exists(path);
            lateWriteError = Record.Exception(() => AtomicFile.WriteAllText(path, "late metadata"));
        }).Returns([]);
        var native = new RecommendationPlaylistService(Mock.Of<IPlaylistManager>(), Mock.Of<IUserManager>(), library.Object, Mock.Of<IPluginLogService>(), Mock.Of<ILogger<RecommendationPlaylistService>>());
        var host = new Mock<IApplicationHost>();
        host.Setup(value => value.Resolve<IRecommendationPlaylistService>()).Returns(native);
        var services = new ServiceCollection();
        services.AddSingleton(host.Object);
        services.AddSingleton(TestMockFactory.CreateAppPaths(_dataPath, _dataPath).Object);
        services.AddSingleton(Mock.Of<IXmlSerializer>());
        services.AddSingleton(Mock.Of<ILogger<Plugin>>());
        using var provider = services.BuildServiceProvider();
        var plugin = ActivatorUtilities.CreateInstance<Plugin>(provider);
        plugin.OnUninstalling();
        Assert.True(inventorySawMetadata);
        Assert.IsType<IOException>(lateWriteError);
        host.Verify(value => value.Resolve<IRecommendationPlaylistService>(), Times.Once);
        library.Verify(value => value.GetItemList(It.IsAny<InternalItemsQuery>()), Times.Once);
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void UninstallNeverDeletesASeparateDataProtectionRingInTheSharedDataRoot()
    {
        var plugin = CreatePlugin();
        var shared = Path.Join(_dataPath, "keys");
        var own = Path.Join(plugin.DataFolderPath, "keys");
        Directory.CreateDirectory(shared);
        Directory.CreateDirectory(own);
        var foreign = Path.Join(shared, $"key-{Guid.NewGuid():D}.xml");
        var foreignTemp = Path.Join(shared, $"{Guid.NewGuid():D}.tmp");
        var owned = Path.Join(own, $"key-{Guid.NewGuid():D}.xml");
        File.WriteAllText(foreign, "another application's key");
        File.WriteAllText(foreignTemp, "another application's pending key");
        File.WriteAllText(owned, "this plugin's key");
        plugin.OnUninstalling();
        Assert.Equal("another application's key", File.ReadAllText(foreign));
        Assert.Equal("another application's pending key", File.ReadAllText(foreignTemp));
        Assert.False(File.Exists(owned));
    }

    [Fact]
    public void UninstallDirectoryEnumerationFailureDoesNotStopIndependentLaterDirectories()
    {
        var plugin = CreatePlugin();
        var keys = Path.Join(plugin.DataFolderPath, "keys");
        var dismissals = Path.Join(plugin.DataFolderPath, "jellyfin-helper-discovery-dismissals");
        Directory.CreateDirectory(keys);
        Directory.CreateDirectory(dismissals);
        var locked = Path.Join(keys, $"key-{Guid.NewGuid():D}.xml");
        var readable = Path.Join(dismissals, $"{Guid.NewGuid():N}.json");
        File.WriteAllText(locked, "unreadable ring");
        File.WriteAllText(readable, "owned dismissal identity");
        var cleaner = new PluginDataCleaner(Mock.Of<ILogger>())
        {
            EnumerateFiles = path => path == keys ? throw new UnauthorizedAccessException("key directory cannot be enumerated") : Directory.EnumerateFiles(path)
        };
        cleaner.Clean(_dataPath, plugin.DataFolderPath, plugin.ConfigurationFilePath, Path.Join(_dataPath, "plugins"), new HashSet<Guid>());
        Assert.True(File.Exists(locked));
        Assert.False(File.Exists(readable));
    }

    [Fact]
    public void UninstallFailedArtifactDeletionKeepsThatFileButRemovesOtherOwnedFiles()
    {
        var plugin = CreatePlugin();
        Directory.CreateDirectory(plugin.DataFolderPath);
        var locked = Path.Join(plugin.DataFolderPath, "title-metadata-v1.json");
        var readable = Path.Join(plugin.DataFolderPath, "ml_weights.json");
        File.WriteAllText(locked, "locked metadata");
        File.WriteAllText(readable, "owned weights");
        var cleaner = new PluginDataCleaner(Mock.Of<ILogger>())
        {
            DeleteArtifact = path => { if (path == locked) throw new IOException("file remains locked"); File.Delete(path); }
        };
        cleaner.Clean(_dataPath, plugin.DataFolderPath, plugin.ConfigurationFilePath, Path.Join(_dataPath, "plugins"), new HashSet<Guid>());
        Assert.True(File.Exists(locked));
        Assert.False(File.Exists(readable));
    }

    [Fact]
    public void UninstallInventoryFailureRetainsOriginalPlaylistEvidenceButCleansIndependentArtifacts()
    {
        var paths = TestMockFactory.CreateAppPaths(_dataPath, _dataPath);
        var library = new Mock<ILibraryManager>();
        library.Setup(value => value.GetItemList(It.IsAny<InternalItemsQuery>())).Throws(new IOException("native inventory unavailable"));
        var host = new Mock<IApplicationHost>();
        var native = new RecommendationPlaylistService(Mock.Of<IPlaylistManager>(), Mock.Of<IUserManager>(), library.Object, Mock.Of<IPluginLogService>(), Mock.Of<ILogger<RecommendationPlaylistService>>());
        host.Setup(value => value.Resolve<IRecommendationPlaylistService>()).Returns(native);
        var plugin = new Plugin(paths.Object, Mock.Of<IXmlSerializer>(), Mock.Of<ILogger<Plugin>>(), host.Object);
        var owner = Guid.NewGuid();
        var item = Guid.NewGuid();
        var journalPath = Path.Join(plugin.DataFolderPath, "jellyfin-helper-playlist-recovery");
        var historyPath = Path.Join(plugin.DataFolderPath, "playlist-exposures-v1");
        var journal = new PlaylistCreationJournal(journalPath);
        var attempt = journal.Begin(owner, new HashSet<Guid>());
        var history = new PlaylistExposureHistory(historyPath);
        history.RecordPublished(owner, Guid.NewGuid(), [new(item, 77, false)]);
        var cache = Path.Join(plugin.DataFolderPath, "title-metadata-v1.json");
        var keys = Path.Join(plugin.DataFolderPath, "keys");
        Directory.CreateDirectory(keys);
        var key = Path.Join(keys, $"key-{Guid.NewGuid():D}.xml");
        File.WriteAllText(key, "own key");
        File.WriteAllText(cache, "own cache");
        File.WriteAllText(plugin.ConfigurationFilePath, "own configuration");
        Assert.Null(Record.Exception(() => plugin.OnUninstalling()));
        Assert.Equal(attempt.Id, new PlaylistCreationJournal(journalPath).Get(owner)!.Id);
        Assert.True(new PlaylistExposureHistory(historyPath).CapturePenalties(owner, [new(item, 77, false)])[item] > 0);
        Assert.False(File.Exists(cache));
        Assert.False(File.Exists(key));
        Assert.False(File.Exists(plugin.ConfigurationFilePath));
    }

    [Fact]
    public void UninstallRetainedPlaylistKeepsItsValidJournalReceiptForReinstallation()
    {
        var paths = TestMockFactory.CreateAppPaths(_dataPath, _dataPath);
        var library = new Mock<ILibraryManager>();
        var host = new Mock<IApplicationHost>();
        var native = new RecommendationPlaylistService(Mock.Of<IPlaylistManager>(), Mock.Of<IUserManager>(), library.Object, Mock.Of<IPluginLogService>(), Mock.Of<ILogger<RecommendationPlaylistService>>());
        host.Setup(value => value.Resolve<IRecommendationPlaylistService>()).Returns(native);
        var plugin = new Plugin(paths.Object, Mock.Of<IXmlSerializer>(), Mock.Of<ILogger<Plugin>>(), host.Object);
        var owner = Guid.NewGuid();
        var movie = Guid.NewGuid();
        var playlist = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner };
        var journalPath = Path.Join(plugin.DataFolderPath, "jellyfin-helper-playlist-recovery");
        var journal = new PlaylistCreationJournal(journalPath);
        var attempt = journal.Begin(owner, new HashSet<Guid>(), requireExposure: true);
        journal.RecordReturned(owner, attempt.Id, playlist.Id);
        journal.RecordMarked(owner, attempt.Id);
        var prediction = new Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.RecommendationResult
        {
            UserId = owner, GeneratedAt = DateTime.UtcNow, Recommendations = [new()
            {
                ItemId = movie, ItemType = "Movie", ScoringFeatures = new CandidateFeatures { FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion }
            }]
        };
        journal.RecordExposure(owner, attempt.Id, new PlaylistExposureHistory.Publication(playlist.Id, prediction.GeneratedAt, [new(movie, 77, false)], [movie], prediction));
        playlist.ProviderIds[RecommendationPlaylistService.ManagedOwnerProviderKey] = owner.ToString("N");
        playlist.ProviderIds[RecommendationPlaylistService.CreationAttemptProviderKey] = attempt.Id.ToString("N");
        playlist.ProviderIds[PlaylistPublicationProof.ProviderKey] = "corrupt proof";
        library.Setup(value => value.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([playlist]);
        library.Setup(value => value.GetItemById(playlist.Id)).Returns(playlist);
        plugin.OnUninstalling();
        library.Verify(value => value.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()), Times.Never);
        var recovered = new PlaylistCreationJournal(journalPath).Get(owner);
        Assert.NotNull(recovered);
        Assert.Equal(attempt.Id, recovered.Id);
        Assert.Equal(movie, Assert.Single(recovered.Exposure!.Titles).LibraryId);
        Assert.Equal(movie, Assert.Single(recovered.Exposure.PublishedItems!));
    }

    [Fact]
    public void UninstallRejectsRedirectedForeignPluginRootsAndOwnKeyringRecreation()
    {
        var plugin = CreatePlugin();
        var foreignRoot = Path.Join(_dataPath, "plugins", "AnotherPlugin");
        Directory.CreateDirectory(foreignRoot);
        var foreign = Path.Join(foreignRoot, "title-metadata-v1.json");
        File.WriteAllText(foreign, "foreign plugin data");
        var ownedRoot = plugin.DataFolderPath;
        Assert.NotNull(PluginServiceRegistrator.ResolveKeyRingDirectory(ownedRoot));
        plugin.SetAttributes(plugin.AssemblyFilePath, foreignRoot, plugin.Version);
        plugin.OnUninstalling();
        Assert.Equal("foreign plugin data", File.ReadAllText(foreign));
        Assert.Null(PluginServiceRegistrator.ResolveKeyRingDirectory(foreignRoot));
        Assert.False(Directory.Exists(Path.Join(foreignRoot, "keys")));
    }

    [Fact]
    public async Task UninstallClosesNewOwnedWritesAndDrainsExistingWritersBeforeCleanup()
    {
        var plugin = CreatePlugin();
        var path = Path.Join(plugin.DataFolderPath, "title-metadata-v1.json");
        Directory.CreateDirectory(plugin.DataFolderPath);
        await File.WriteAllTextAsync(path, "original", TestContext.Current.CancellationToken);
        var lease = Assert.IsType<IDisposable>(plugin.EnterDataMutation(path), exactMatch: false);
        var drain = plugin.DataLifecycle.CloseAndDrainAsync();
        Assert.False(drain.IsCompleted);
        Task newFlow;
        using (ExecutionContext.SuppressFlow())
        {
            newFlow = Task.Run(() => Assert.Throws<IOException>(() => AtomicFile.WriteAllText(path, "late writer")), TestContext.Current.CancellationToken);
        }

        await newFlow.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        await AtomicFile.WriteAllTextAsync(path, "admitted nested write", cancellationToken: TestContext.Current.CancellationToken);
        Assert.Equal("admitted nested write", await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));
        lease.Dispose();
        await drain.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        plugin.OnUninstalling();
        Assert.False(File.Exists(path));
        Assert.Throws<IOException>(() => AtomicFile.WriteAllText(path, "resurrected"));
        Assert.False(Directory.Exists(plugin.DataFolderPath));
    }

    [Fact]
    public async Task AChildExecutionContextCannotRetainWriteAdmissionAfterItsCapturedLeaseAndDrainFinish()
    {
        var plugin = CreatePlugin();
        var path = Path.Join(plugin.DataFolderPath, "title-metadata-v1.json");
        var admitted = plugin.EnterDataMutation(path)!;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var child = Task.Run(async () =>
        {
            started.TrySetResult();
            await release.Task.WaitAsync(TestContext.Current.CancellationToken);
            await AtomicFile.WriteAllTextAsync(path, "must not be resurrected", cancellationToken: TestContext.Current.CancellationToken);
        }, TestContext.Current.CancellationToken);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            var drain = plugin.DataLifecycle.CloseAndDrainAsync();
            Assert.False(drain.IsCompleted);
            admitted.Dispose();
            await drain.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
            release.TrySetResult();
            await Assert.ThrowsAsync<IOException>(() => child.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.False(File.Exists(path));
        }
        finally
        {
            admitted.Dispose();
            release.TrySetResult();
            var error = await Record.ExceptionAsync(() => child.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            if (error is not null) Assert.IsType<IOException>(error);
        }
    }

    [Fact]
    public async Task AClosedLifecycleStillDrainsAnAdmittedNestedLeaseAfterItsParentIsDisposed()
    {
        var plugin = CreatePlugin();
        var path = Path.Join(plugin.DataFolderPath, "title-metadata-v1.json");
        using var parent = plugin.EnterDataMutation(path)!;
        var drain = plugin.DataLifecycle.CloseAndDrainAsync();
        using var nested = plugin.EnterDataMutation(path)!;
        parent.Dispose();
        Assert.False(drain.IsCompleted);
        await AtomicFile.WriteAllTextAsync(path, "nested owner completed", cancellationToken: TestContext.Current.CancellationToken);
        Assert.False(drain.IsCompleted);
        nested.Dispose();
        await drain.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken);
        Assert.Equal("nested owner completed", await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));
        Assert.Throws<IOException>(() => plugin.EnterDataMutation(path));
    }

    [Fact]
    public void OnUninstalling_PlaylistNamePrefixMismatch_DoesNotDelete()
    {
        // Only exact "🎬 Recommended for " prefix must delete.
        var playlistsRoot = Path.Join(_dataPath, "playlists");
        Directory.CreateDirectory(playlistsRoot);
        var closelyNamed = Path.Join(playlistsRoot, "🎬 Recommended Movies of 2024");
        Directory.CreateDirectory(closelyNamed);

        var plugin = CreatePlugin();
        plugin.OnUninstalling();

        Assert.True(Directory.Exists(closelyNamed));
    }

    [Fact]
    public void OnUninstalling_MissingPlaylistsDirectory_DoesNotThrow()
    {
        // No playlists dir exists - must short-circuit without throwing.
        var plugin = CreatePlugin();
        var ex = Record.Exception(() => plugin.OnUninstalling());
        Assert.Null(ex);
    }

    [Fact]
    public void Logger_ExposesTheInjectedLoggerInstance()
    {
        // Internal helpers (InjectScript, cleanup, etc.) log through Plugin.Logger and must share the plugin's ILogger<Plugin> category.
        var appPathsMock = TestMockFactory.CreateAppPaths(dataPath: _dataPath, configPath: _dataPath);
        appPathsMock.Setup(p => p.WebPath).Returns(_webPath);
        var xmlSerializerMock = new Mock<IXmlSerializer>();
        var loggerMock = new Mock<ILogger<Plugin>>();
        loggerMock.Setup(l => l.IsEnabled(It.IsAny<LogLevel>())).Returns(true);

        var plugin = new Plugin(appPathsMock.Object, xmlSerializerMock.Object, loggerMock.Object);

        Assert.Same(loggerMock.Object, plugin.Logger);
    }

    [Fact]
    public void UpdateConfiguration_PluginConfiguration_NormalizesAlphaRangeBeforePersisting()
    {
        // UpdateConfiguration is the override Jellyfin invokes when the operator saves the config page. A PluginConfiguration whose Min > Max must be normalized (swapped) before base persistence so downstream ensemble scoring never sees an inverted range.
        var config = new global::Jellyfin.Plugin.JellyfinHelper.Configuration.PluginConfiguration();
        var configType = typeof(global::Jellyfin.Plugin.JellyfinHelper.Configuration.PluginConfiguration);
        var minField = configType.GetField("_ensembleAlphaMin", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        var maxField = configType.GetField("_ensembleAlphaMax", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(minField);
        Assert.NotNull(maxField);
        minField!.SetValue(config, 0.9); // Min above Max - the inverted state UpdateConfiguration must fix
        maxField!.SetValue(config, 0.2);

        var plugin = CreatePlugin();
        var ex = Record.Exception(() => plugin.UpdateConfiguration(config));

        Assert.Null(ex);
        Assert.True(
            config.EnsembleAlphaMin <= config.EnsembleAlphaMax,
            "UpdateConfiguration must normalize the alpha range so Min <= Max before persisting");
    }

    [Fact]
    public void OnUninstalling_LockedRecommendationPlaylistFolder_SkipsItWithoutThrowing()
    {
        // Uninstall purges every managed recommendation playlist folder.
        var playlistsRoot = Path.Join(_dataPath, "playlists");
        Directory.CreateDirectory(playlistsRoot);
        var lockedManaged = Path.Join(playlistsRoot, RecommendationPlaylistService.PlaylistNamePrefix + " for Bob");
        var freeManaged = Path.Join(playlistsRoot, RecommendationPlaylistService.PlaylistNamePrefix + " for Carol");
        Directory.CreateDirectory(lockedManaged);
        Directory.CreateDirectory(freeManaged);
        File.WriteAllText(Path.Join(freeManaged, "playlist.xml"), "<x/>");
        var lockedFile = Path.Join(lockedManaged, "playlist.xml");
        File.WriteAllText(lockedFile, "<x/>");

        var plugin = CreatePlugin();

        // A FileShare.None handle only makes Directory.Delete(recursive) throw on Windows. On POSIX (Linux CI, Docker) an open exclusive handle does NOT block unlink, so the folder is deleted regardless and the per-folder catch is never reached.
        if (OperatingSystem.IsWindows())
        {
            using (new FileStream(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var ex = Record.Exception(() => plugin.OnUninstalling());

                Assert.Null(ex);
                Assert.True(Directory.Exists(lockedManaged), "the locked managed folder must survive - the per-folder catch skips it");
                Assert.True(Directory.Exists(freeManaged), "an unlocked name-only folder is not proof of plugin ownership");
            }
        }
        else
        {
            var ex = Record.Exception(() => plugin.OnUninstalling());

            Assert.Null(ex);
            Assert.True(Directory.Exists(lockedManaged), "name-only folders are not plugin ownership proof");
            Assert.True(Directory.Exists(freeManaged), "name-only folders are not plugin ownership proof");
        }
    }

    [Fact]
    public void OnUninstalling_LockedDataFile_SkipsItAndDeletesOthers()
    {
        // Uninstall sweeps every jellyfin-helper-*.json data file.
        var lockedFile = Path.Join(_dataPath, "jellyfin-helper-statistics-latest.json");
        var freeFile = Path.Join(_dataPath, "jellyfin-helper-recommendations-latest.json");
        File.WriteAllText(lockedFile, "{}");
        File.WriteAllText(freeFile, "{}");

        var plugin = CreatePlugin();

        if (OperatingSystem.IsWindows())
        {
            using (new FileStream(lockedFile, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var ex = Record.Exception(() => plugin.OnUninstalling());

                Assert.Null(ex);
                Assert.True(File.Exists(lockedFile), "the locked data file must survive - the per-file catch skips it");
                Assert.False(File.Exists(freeFile), "the unlocked data file must still be deleted after the locked one is skipped");
                Assert.True(Directory.Exists(_dataPath), "the data directory itself must remain intact");
            }
        }
        else
        {
            var ex = Record.Exception(() => plugin.OnUninstalling());

            Assert.Null(ex);
            Assert.False(File.Exists(lockedFile), "matching data files must be swept on uninstall");
            Assert.False(File.Exists(freeFile), "matching data files must be swept on uninstall");
            Assert.True(Directory.Exists(_dataPath), "the data directory itself must remain intact");
        }
    }
}
