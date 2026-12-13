using System.Collections.Immutable;
using System.Collections.ObjectModel;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Database.Implementations.Interfaces;
using Jellyfin.Database.Implementations.Locking;
using Jellyfin.Plugin.JellyfinHelper.Configuration;
using Jellyfin.Plugin.JellyfinHelper.Services.ConfigAccess;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Playlist;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Model.Playlists;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Recommendation.Playlist;

public sealed class RecommendationPlaylistServiceTests : IDisposable
{
    private readonly Mock<IPlaylistManager> _playlistManagerMock = new();
    private readonly Mock<IUserManager> _userManagerMock = new();
    private readonly Mock<ILibraryManager> _libraryManagerMock = new();
    private readonly Mock<IPluginLogService> _pluginLogMock = new();
    private readonly Mock<ILogger<RecommendationPlaylistService>> _loggerMock = new();
    private readonly Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> _createdPlaylists = new();
    private readonly HashSet<Guid> _populatedPlaylists = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, long> _registrationSignals = new();
    private readonly string _recoveryDirectory = Path.Join(Path.GetTempPath(), "opencode", "review86-native-recovery-" + Guid.NewGuid().ToString("N"));
    private long _registrationSequence;

    public void Dispose()
    {
        if (Directory.Exists(_recoveryDirectory)) Directory.Delete(_recoveryDirectory, recursive: true);
        GC.SuppressFinalize(this);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyVerifiedPublishedPlaylistEntriesEstablishRepeatHistory(bool creationFails)
    {
        var result = CreateResult(Guid.NewGuid(), "viewer", 1);
        SetupEnabledUsers([result]);
        SetupPlaylistQuery();
        var item = new Movie { Id = result.Recommendations[0].ItemId, Path = "/media/published.mkv", ProviderIds = new() { ["Tmdb"] = "11" } };
        _libraryManagerMock.Setup(library => library.GetItemById(item.Id)).Returns(item);
        if (creationFails)
        {
            _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).ThrowsAsync(new IOException("creation unavailable"));
        }
        else
        {
            _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).ReturnsAsync(() => new PlaylistCreationResult(Guid.NewGuid().ToString()));
        }

        var history = new PlaylistExposureHistory();
        var service = CreateSut(libraryServices: new PlaylistLibraryServices(null, null) { ExposureHistory = history });
        var sync = await service.UpdatePlaylistsForAllUsersAsync([result], TestContext.Current.CancellationToken);
        Assert.Equal(creationFails ? 0 : 1, sync.PlaylistsCreated);
        var penalty = history.CapturePenalties(result.UserId, [new(item.Id, 11, false)])[item.Id];
        if (creationFails) Assert.Equal(0, penalty);
        else Assert.InRange(penalty, .29, .30);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TwentyRichlyCapturedTitlesPublishWithAllPredictionEvidenceAndRecoverPriorPreCreateFailures(bool restoredAttempt)
    {
        var owner = new User("viewer", "test", "test");
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var inventory = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent };
        ArrangeOwnedInventory(owner, inventory, hostPopulatesEntries: false);
        var at = new DateTime(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
        var pool = Enumerable.Range(0, 25).Select(index => CreateRichPredictionItem(index, at)).ToArray();
        var input = new RecommendationResult
        {
            UserId = owner.Id, UserName = owner.Username, GeneratedAt = at,
            Recommendations = new Collection<RecommendedItem>(pool.Take(20).ToArray()), PlaylistCandidates = pool, PlaylistSelectionSeed = 1
        };
        var original = System.Text.Json.JsonSerializer.Serialize(input, Jellyfin.Plugin.JellyfinHelper.Services.JsonDefaults.Options);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(original) > 256 * 1024);
        var movies = pool.ToDictionary(item => item.ItemId, item => new Movie { Id = item.ItemId, Path = "/media/" + item.ItemId + ".mkv", ProviderIds = new() { ["Tmdb"] = item.TmdbId.ToString(System.Globalization.CultureInfo.InvariantCulture) } });
        _libraryManagerMock.Setup(library => library.GetItemById(It.IsAny<Guid>())).Returns((Guid id) => movies.GetValueOrDefault(id) as BaseItem ?? inventory.GetValueOrDefault(id));
        Guid[]? delivered = null;
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns((PlaylistCreationRequest request) =>
        {
            delivered = request.ItemIdList.ToArray();
            var replacement = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, LinkedChildren = delivered.Select(id => LinkedChild.Create(movies[id])).ToArray() };
            inventory.Add(replacement.Id, replacement);
            return Task.FromResult(new PlaylistCreationResult(replacement.Id.ToString()));
        });
        if (restoredAttempt) new PlaylistCreationJournal(_recoveryDirectory).Begin(owner.Id, new HashSet<Guid> { incumbent.Id }, requireExposure: true);
        var files = new System.IO.Abstractions.TestingHelpers.MockFileSystem();
        var directory = Path.Join(_recoveryDirectory, "exposures");
        var clock = new PublicationClock(at.AddMinutes(1));
        var history = new PlaylistExposureHistory(directory, files, files.File.WriteAllText) { Clock = clock };
        var sync = await CreateSut(libraryServices: new PlaylistLibraryServices(null, null) { ExposureHistory = history }).UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken);
        Assert.True(sync.PlaylistsFailed == 0, string.Join("\n", _pluginLogMock.Invocations.Select(invocation => string.Join(" ", invocation.Arguments))));
        Assert.Equal(1, sync.PlaylistsCreated);
        Assert.Equal(20, sync.TotalItemsAdded);
        Assert.Equal(20, delivered!.Length);
        _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()), Times.Once);
        Assert.DoesNotContain(incumbent.Id, inventory.Keys);
        Assert.Empty(new PlaylistCreationJournal(_recoveryDirectory).Pending());
        var published = new PlaylistExposureHistory(directory, files, files.File.WriteAllText) { Clock = clock }.LastPublishedSelection(owner.Id)!;
        Assert.Equal(20, published.Recommendations.Count);
        Assert.Equal(5, published.TrainingContrasts!.Count);
        Assert.Equal(delivered, published.Recommendations.Select(item => item.ItemId));
        foreach (var item in published.Recommendations.Concat(published.TrainingContrasts))
        {
            var captured = Assert.Single(pool, candidate => candidate.ItemId == item.ItemId);
            Assert.Equal(System.Text.Json.JsonSerializer.Serialize(captured, Jellyfin.Plugin.JellyfinHelper.Services.JsonDefaults.Options), System.Text.Json.JsonSerializer.Serialize(item, Jellyfin.Plugin.JellyfinHelper.Services.JsonDefaults.Options));
        }

        Assert.Equal(original, System.Text.Json.JsonSerializer.Serialize(input, Jellyfin.Plugin.JellyfinHelper.Services.JsonDefaults.Options));
    }

    private static RecommendedItem CreateRichPredictionItem(int index, DateTime at)
    {
        var id = Guid.NewGuid();
        var credits = new CreditMetadataSnapshot
        {
            SourceItemId = id, TmdbId = 1000 + index,
            Cast = new CreditField
            {
                AcquiredAtUtc = at.AddMinutes(-2), Complete = true,
                People = Enumerable.Range(0, 120).Select(person => new PersonCredit
                {
                    Name = "Captured actor " + index + " / " + person, Kind = PersonKind.Actor,
                    Identities = [new("tmdb", ((index * 1000) + person + 1).ToString(System.Globalization.CultureInfo.InvariantCulture))], BillingWeight = 1.0 / (person + 1)
                }).ToImmutableArray()
            },
            Crew = new CreditField { AcquiredAtUtc = at.AddMinutes(-3), Complete = true, People = [] },
            ProductionCountries = ["JP"], CountriesAcquiredAtUtc = at.AddMinutes(-4)
        };
        return new RecommendedItem
        {
            ItemId = id, TmdbId = credits.TmdbId, ItemType = "Movie", Name = "Captured title " + index, Score = .9 - (index * .001), Genres = ["Action"],
            Credits = credits, ScoringFeatures = new CandidateFeatures { FeatureDerivationVersion = 3, GenreSimilarity = .8, ContentFitAffinity = .8, ContentFitSupport = .8, Credits = credits, HasPeopleMetadata = true, ContentTasteKey = id },
            TitleMetadata = new TitleMetadataSnapshot { TmdbId = credits.TmdbId, Source = "seerr", FetchedAtUtc = at.AddMinutes(-5), GenreIds = [28], Credits = credits with { SourceItemId = Guid.Empty } }
        };
    }

    [Fact]
    public void ExposureCaptureUsesThePhysicalSeriesParentAndNeverVirtualOrOrphanEpisodes()
    {
        var parent = new Series { Id = Guid.NewGuid(), Path = "/media/show", ProviderIds = new() { ["Tmdb"] = "11" } };
        var episode = new Episode { Id = Guid.NewGuid(), SeriesId = parent.Id, Path = "/media/show/episode.mkv" };
        var orphan = new Episode { Id = Guid.NewGuid(), Path = "/media/orphan.mkv" };
        var virtualParent = new Series { Id = Guid.NewGuid(), Path = "/media/other-show", ProviderIds = new() { ["Tmdb"] = "12" } };
        var stub = new Episode { Id = Guid.NewGuid(), SeriesId = virtualParent.Id, Path = "/media/stub.mkv", IsVirtualItem = true };
        var items = new Dictionary<Guid, BaseItem> { [parent.Id] = parent, [virtualParent.Id] = virtualParent, [episode.Id] = episode, [orphan.Id] = orphan, [stub.Id] = stub };
        _libraryManagerMock.Setup(library => library.GetItemById(It.IsAny<Guid>())).Returns((Guid id) => items.GetValueOrDefault(id));
        var captured = Assert.Single(RecommendationPlaylistService.CaptureExposureTitles([episode.Id, orphan.Id, stub.Id], _libraryManagerMock.Object, null));
        Assert.Equal(new PlaylistExposureHistory.Title(parent.Id, 11, true), captured);
        Assert.Empty(RecommendationPlaylistService.CaptureExposureTitles([stub.Id], _libraryManagerMock.Object, null));
    }

    [Fact]
    public void LegacyOwnerMarkedPlaylistsCannotRecoverUnknownPublicationMembershipFromCurrentLinks()
    {
        var owner = Guid.NewGuid();
        var item = new Movie { Id = Guid.NewGuid(), Path = "/media/movie.mkv" };
        _libraryManagerMock.Setup(library => library.GetItemById(item.Id)).Returns(item);
        var created = DateTime.UtcNow.AddDays(-7);
        var managed = new MediaBrowser.Controller.Playlists.Playlist
        {
            Id = Guid.NewGuid(), OwnerUserId = owner, DateCreated = created,
            ProviderIds = new() { [RecommendationPlaylistService.ManagedOwnerProviderKey] = owner.ToString("N") },
            LinkedChildren = [new LinkedChild { Type = MediaBrowser.Controller.Entities.LinkedChildType.Manual, ItemId = item.Id }]
        };
        var manual = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner, DateCreated = created, LinkedChildren = managed.LinkedChildren };
        Assert.Empty(RecommendationPlaylistService.RecoverExposures(owner, [managed, manual]));
        _libraryManagerMock.Verify(library => library.GetItemById(It.IsAny<Guid>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeUninstallDeletesOnlyUnchangedMarkedOwnerAttemptsAndNeverNameOnlyManualPlaylists(bool replacementIdentity)
    {
        var owner = Guid.NewGuid();
        var attempt = Guid.NewGuid();
        var managed = new MediaBrowser.Controller.Playlists.Playlist
        {
            Id = Guid.NewGuid(), OwnerUserId = owner, Name = "owner renamed this playlist", ProviderIds = new()
            {
                [RecommendationPlaylistService.ManagedOwnerProviderKey] = owner.ToString("N"),
                [RecommendationPlaylistService.CreationAttemptProviderKey] = attempt.ToString("N")
            }
        };
        var manual = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner, Name = RecommendationPlaylistService.BuildPlaylistName("viewer") };
        var foreign = new MediaBrowser.Controller.Playlists.Playlist { Id = managed.Id, OwnerUserId = owner, ProviderIds = new(managed.ProviderIds) };
        _libraryManagerMock.Setup(library => library.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([managed, manual]);
        _libraryManagerMock.Setup(library => library.GetItemById(managed.Id)).Returns(replacementIdentity ? foreign : managed);
        var removed = await CreateSut().RemoveVerifiedForUninstallAsync(TestContext.Current.CancellationToken);
        Assert.Equal(replacementIdentity ? 0 : 1, removed);
        _libraryManagerMock.Verify(library => library.DeleteItem(manual, It.IsAny<DeleteOptions>()), Times.Never);
        _libraryManagerMock.Verify(library => library.DeleteItem(It.Is<BaseItem>(item => ReferenceEquals(item, foreign)), It.IsAny<DeleteOptions>()), Times.Never);
        _libraryManagerMock.Verify(library => library.DeleteItem(It.Is<BaseItem>(item => ReferenceEquals(item, managed)), It.IsAny<DeleteOptions>()), replacementIdentity ? Times.Never() : Times.Once());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OriginalPublicationProofRecoversOnlyPluginPublishedTitlesAfterManualMembershipEdits(bool removeOriginal)
    {
        var owner = new User("viewer", "test", "test");
        var inventory = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist>();
        ArrangeOwnedInventory(owner, inventory, hostPopulatesEntries: false);
        var plan = CreateResult(owner.Id, owner.Username, 1);
        var original = new Movie { Id = plan.Recommendations[0].ItemId, Path = "/media/original.mkv", ProviderIds = new() { ["Tmdb"] = "77" } };
        var manual = new Movie { Id = Guid.NewGuid(), Path = "/media/manual.mkv", ProviderIds = new() { ["Tmdb"] = "88" } };
        _libraryManagerMock.Setup(library => library.GetItemById(It.IsAny<Guid>())).Returns((Guid id) =>
        {
            if (id == original.Id) return original;
            return id == manual.Id ? manual : inventory.GetValueOrDefault(id);
        });
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns((PlaylistCreationRequest request) =>
        {
            var replacement = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, LinkedChildren = [LinkedChild.Create(original)] };
            inventory.Add(replacement.Id, replacement);
            return Task.FromResult(new PlaylistCreationResult(replacement.Id.ToString()));
        });
        var clock = new PublicationClock(DateTime.UtcNow.AddMinutes(-1));
        var history = new PlaylistExposureHistory { Clock = clock };
        Assert.Equal(1, (await CreateSut(libraryServices: new PlaylistLibraryServices(null, null) { ExposureHistory = history }).UpdatePlaylistsForAllUsersAsync([plan], TestContext.Current.CancellationToken)).PlaylistsCreated);
        var published = Assert.Single(inventory.Values);
        Assert.NotNull(published.ProviderIds.GetValueOrDefault(PlaylistPublicationProof.ProviderKey));
        published.LinkedChildren = removeOriginal ? [LinkedChild.Create(manual)] : [LinkedChild.Create(original), LinkedChild.Create(manual)];
        published.DateCreated = clock.Now.AddDays(6); // Later host edits cannot renew publication time either.
        clock.Now = clock.Now.AddDays(7);
        var recovered = new PlaylistExposureHistory { Clock = clock, RecoverPublished = id => RecommendationPlaylistService.RecoverExposures(id, inventory.Values.Cast<BaseItem>().ToArray()) };
        var penalties = recovered.CapturePenalties(owner.Id, [new(original.Id, 77, false), new(manual.Id, 88, false)]);
        Assert.Equal(.175, penalties[original.Id], 12);
        Assert.Equal(0, penalties[manual.Id]);
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("playlist")]
    [InlineData("attempt")]
    [InlineData("version")]
    [InlineData("json")]
    [InlineData("oversized")]
    public void DamagedPublicationProofDefersOnlyItsOwnersRecoveryInsteadOfReadingManualLinks(string damage)
    {
        var owner = Guid.NewGuid();
        var attempt = Guid.NewGuid();
        var item = Guid.NewGuid();
        var playlist = new MediaBrowser.Controller.Playlists.Playlist
        {
            Id = Guid.NewGuid(), OwnerUserId = owner, ProviderIds = new()
            {
                [RecommendationPlaylistService.ManagedOwnerProviderKey] = owner.ToString("N"),
                [RecommendationPlaylistService.CreationAttemptProviderKey] = attempt.ToString("N")
            }
        };
        var proof = PlaylistPublicationProof.Capture(owner, attempt, new(playlist.Id, DateTime.UtcNow.AddMinutes(-1), [new(item, 77, false)], [item]));
        var json = System.Text.Json.Nodes.JsonNode.Parse(proof)!;
        if (damage is "owner" or "playlist" or "attempt") json[damage] = Guid.NewGuid();
        if (damage == "version") json[damage] = 2;
        playlist.ProviderIds[PlaylistPublicationProof.ProviderKey] = damage switch
        {
            "json" => "{",
            "oversized" => new string('x', 256 * 1024 + 1),
            _ => json.ToJsonString()
        };
        Assert.Throws<IOException>(() => RecommendationPlaylistService.RecoverExposures(owner, [playlist]));
        Assert.Empty(RecommendationPlaylistService.RecoverExposures(Guid.NewGuid(), [playlist]));
    }

    [Fact]
    public async Task ExposurePersistenceFailureKeepsTheIncumbentAndRetainsAnExactPendingPublication()
    {
        var owner = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var replacement = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id };
        var playlists = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent };
        ArrangeOwnedInventory(owner, playlists, hostPopulatesEntries: false);
        var result = CreateResult(owner.Id, owner.Username, 1);
        var movie = new Movie { Id = result.Recommendations[0].ItemId, Path = "/media/published.mkv" };
        _libraryManagerMock.Setup(library => library.GetItemById(It.IsAny<Guid>())).Returns((Guid id) =>
        {
            if (playlists.TryGetValue(id, out var playlist)) return playlist;
            return id == movie.Id ? movie : null;
        });
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns((PlaylistCreationRequest request) =>
        {
            replacement.LinkedChildren = [LinkedChild.Create(movie)];
            playlists[replacement.Id] = replacement;
            return Task.FromResult(new PlaylistCreationResult(replacement.Id.ToString()));
        });
        var files = new System.IO.Abstractions.TestingHelpers.MockFileSystem();
        var failed = true;
        var exposurePath = Path.Join(_recoveryDirectory, "exposures");
        var history = new PlaylistExposureHistory(exposurePath, files, (path, text) =>
        {
            if (failed && path.EndsWith(".json", StringComparison.Ordinal)) throw new IOException("exposure state cannot commit");
            files.File.WriteAllText(path, text);
        });
        var service = CreateSut(libraryServices: new PlaylistLibraryServices(null, null) { ExposureHistory = history });
        var sync = await service.UpdatePlaylistsForAllUsersAsync([result], TestContext.Current.CancellationToken);
        Assert.Equal(0, sync.PlaylistsCreated);
        Assert.Equal(1, sync.PlaylistsFailed);
        Assert.True(playlists.ContainsKey(incumbent.Id));
        _libraryManagerMock.Verify(library => library.DeleteItem(It.Is<BaseItem>(item => item.Id == incumbent.Id), It.IsAny<DeleteOptions>(), It.IsAny<bool>()), Times.Never);
        failed = false;
        Assert.InRange(history.CapturePenalties(owner.Id, [new(movie.Id, 0, false)])[movie.Id], .29, .30);
    }

    [Fact]
    public async Task APartiallyPersistedPlaylistDoesNotMarkItsMissingRequestedTitlesAsShown()
    {
        var owner = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        var replacement = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id };
        var playlists = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist>();
        ArrangeOwnedInventory(owner, playlists, hostPopulatesEntries: false);
        var result = CreateResult(owner.Id, owner.Username, 2);
        var movies = result.Recommendations.Select(item => new Movie { Id = item.ItemId, Path = "/media/" + item.ItemId + ".mkv" }).ToDictionary(item => item.Id);
        _libraryManagerMock.Setup(library => library.GetItemById(It.IsAny<Guid>())).Returns((Guid id) => playlists.TryGetValue(id, out var playlist) ? playlist : movies.GetValueOrDefault(id));
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns((PlaylistCreationRequest request) =>
        {
            replacement.LinkedChildren = [LinkedChild.Create(movies[result.Recommendations[0].ItemId])];
            playlists[replacement.Id] = replacement;
            return Task.FromResult(new PlaylistCreationResult(replacement.Id.ToString()));
        });
        var history = new PlaylistExposureHistory();
        var sync = await CreateSut(libraryServices: new PlaylistLibraryServices(null, null) { ExposureHistory = history }).UpdatePlaylistsForAllUsersAsync([result], TestContext.Current.CancellationToken);
        Assert.Equal(1, sync.TotalItemsAdded);
        var penalties = history.CapturePenalties(owner.Id, result.Recommendations.Select(item => new PlaylistExposureHistory.Title(item.ItemId, 0, false)).ToArray());
        Assert.InRange(penalties[result.Recommendations[0].ItemId], .29, .30);
        Assert.Equal(0, penalties[result.Recommendations[1].ItemId]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedExposureCommitResumesTheVerifiedReplacementAcrossRestartBeforeAnyFurtherCreate(bool failPendingWrite)
    {
        var owner = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var playlists = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent };
        ArrangeOwnedInventory(owner, playlists, hostPopulatesEntries: false);
        var input = CreateResult(owner.Id, owner.Username, 1);
        var movie = new Movie { Id = input.Recommendations[0].ItemId, Path = "/media/published.mkv" };
        _libraryManagerMock.Setup(library => library.GetItemById(It.IsAny<Guid>())).Returns((Guid id) =>
        {
            if (playlists.TryGetValue(id, out var playlist)) return playlist;
            return id == movie.Id ? movie : null;
        });
        var creates = 0;
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns((PlaylistCreationRequest request) =>
        {
            creates++;
            var replacement = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, LinkedChildren = [LinkedChild.Create(movie)] };
            playlists.Add(replacement.Id, replacement);
            return Task.FromResult(new PlaylistCreationResult(replacement.Id.ToString()));
        });
        var files = new System.IO.Abstractions.TestingHelpers.MockFileSystem();
        var directory = Path.Join(_recoveryDirectory, "exposures");
        var clock = new PublicationClock(DateTime.UtcNow);
        var fails = false;
        void Write(string path, string text)
        {
            if (fails && path.EndsWith(failPendingWrite ? ".pending" : ".json", StringComparison.Ordinal)) throw new IOException("exposure persistence unavailable");
            files.File.WriteAllText(path, text);
        }

        var history = new PlaylistExposureHistory(directory, files, Write) { Clock = clock };
        history.RecordPublished(owner.Id, Guid.NewGuid(), [new(Guid.NewGuid(), 12, false)]);
        fails = true;
        var service = CreateSut(libraryServices: new PlaylistLibraryServices(null, null) { ExposureHistory = history });
        Assert.Equal(1, (await service.UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken)).PlaylistsFailed);
        Assert.Equal(1, creates);
        Assert.True(playlists.ContainsKey(incumbent.Id));
        Assert.Equal(1, (await service.UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken)).PlaylistsFailed);
        Assert.Equal(1, creates);
        fails = false;
        clock.Now = clock.Now.AddDays(7);
        var restoredHistory = new PlaylistExposureHistory(directory, files, Write) { Clock = clock };
        var restarted = CreateSut(libraryServices: new PlaylistLibraryServices(null, null) { ExposureHistory = restoredHistory });
        var resumed = await restarted.UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken);
        Assert.Equal(0, resumed.PlaylistsFailed);
        Assert.Equal(1, resumed.PlaylistsCreated);
        Assert.Equal(1, creates);
        Assert.Single(playlists);
        Assert.Equal(.175, restoredHistory.CapturePenalties(owner.Id, [new(movie.Id, 0, false)])[movie.Id], 12);
    }

    [Theory]
    [InlineData("empty", false, false)]
    [InlineData("empty", true, false)]
    [InlineData("add", false, false)]
    [InlineData("add", true, false)]
    [InlineData("partial", false, false)]
    [InlineData("partial", true, false)]
    [InlineData("unchanged", false, true)]
    [InlineData("unchanged", true, true)]
    public async Task HistoricalReceiptReplayHandlesCurrentMembershipAndRetainsLegacyDeletionGuards(string edit, bool useLinkedStore, bool protectManual)
    {
        var owner = new User("viewer", "test", "test");
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var inventory = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent };
        ArrangeOwnedInventory(owner, inventory, hostPopulatesEntries: false);
        if (protectManual)
        {
            var journal = new PlaylistCreationJournal(_recoveryDirectory);
            var previous = journal.Begin(owner.Id, new HashSet<Guid> { incumbent.Id });
            Assert.True(journal.Complete(owner.Id, previous.Id, cancellationToken: TestContext.Current.CancellationToken));
        }

        var manual = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = incumbent.Name };
        if (protectManual) inventory.Add(manual.Id, manual);
        var input = CreateResult(owner.Id, owner.Username, edit == "partial" ? 2 : 1);
        var movies = input.Recommendations.Select(item => new Movie { Id = item.ItemId, Path = "/media/" + item.ItemId + ".mkv" }).ToDictionary(item => item.Id);
        var inserted = new Movie { Id = Guid.NewGuid(), Path = "/media/manual-insertion.mkv" };
        movies.Add(inserted.Id, inserted);
        foreach (var movie in movies.Values) _libraryManagerMock.Setup(library => library.GetItemById(movie.Id)).Returns(movie);
        var creates = 0;
        MediaBrowser.Controller.Playlists.Playlist? replacement = null;
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns((PlaylistCreationRequest request) =>
        {
            creates++;
            replacement = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, LinkedChildren = request.ItemIdList.Select(id => LinkedChild.Create(movies[id])).ToArray() };
            inventory.Add(replacement.Id, replacement);
            return Task.FromResult(new PlaylistCreationResult(replacement.Id.ToString()));
        });
        var linked = new Mock<ILinkedChildrenService>();
        linked.Setup(store => store.GetLinkedChildrenIds(It.IsAny<Guid>(), It.IsAny<int>())).Returns((Guid id, int _) => inventory[id].LinkedChildren.Select(child => child.ItemId!.Value).ToArray());
        var files = new System.IO.Abstractions.TestingHelpers.MockFileSystem();
        var directory = Path.Join(_recoveryDirectory, "exposures");
        var clock = new PublicationClock(DateTime.UtcNow);
        var fails = true;
        var history = new PlaylistExposureHistory(directory, files, (path, text) =>
        {
            if (fails && path.EndsWith(".json", StringComparison.Ordinal)) throw new IOException("exposure commit unavailable");
            files.File.WriteAllText(path, text);
        }) { Clock = clock };
        var service = CreateSut(libraryServices: new PlaylistLibraryServices(null, null) { ExposureHistory = history, LinkedChildren = useLinkedStore ? linked.Object : null });
        Assert.Equal(1, (await service.UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken)).PlaylistsFailed);
        Assert.NotNull(replacement);
        replacement.LinkedChildren = edit switch
        {
            "empty" => [],
            "add" => replacement.LinkedChildren.Append(LinkedChild.Create(inserted)).ToArray(),
            "partial" => replacement.LinkedChildren.Take(1).ToArray(),
            _ => replacement.LinkedChildren
        };
        var currentCount = replacement.LinkedChildren.Length;
        fails = false;
        clock.Now = clock.Now.AddDays(7);
        var restored = new PlaylistExposureHistory(directory, files, files.File.WriteAllText) { Clock = clock };
        var restarted = CreateSut(libraryServices: new PlaylistLibraryServices(null, null) { ExposureHistory = restored, LinkedChildren = useLinkedStore ? linked.Object : null });
        var resumed = await restarted.UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken);
        Assert.Equal(0, resumed.PlaylistsFailed);
        Assert.Equal(currentCount == 0 ? 0 : 1, resumed.PlaylistsCreated);
        Assert.Equal(currentCount, resumed.TotalItemsAdded);
        Assert.Equal(1, creates);
        Assert.Equal(currentCount == 0, inventory.ContainsKey(incumbent.Id));
        if (protectManual) Assert.True(inventory.ContainsKey(manual.Id));
        var penalties = restored.CapturePenalties(owner.Id, movies.Values.Select(movie => new PlaylistExposureHistory.Title(movie.Id, 0, false)).ToArray());
        Assert.All(input.Recommendations, item => Assert.Equal(.175, penalties[item.ItemId], 12));
        Assert.Equal(0, penalties[inserted.Id]);
        Assert.Equal(input.Recommendations.Select(item => item.ItemId), restored.LastPublishedSelection(owner.Id)!.Recommendations.Select(item => item.ItemId));
        Assert.Null(new PlaylistCreationJournal(_recoveryDirectory).Get(owner.Id));
        if (currentCount == 0)
        {
            Assert.Equal(1, (await restarted.UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken)).PlaylistsCreated);
            Assert.Equal(2, creates);
            Assert.False(inventory.ContainsKey(incumbent.Id));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnreadablePredictionSnapshotsCannotReachHostCreation(bool defaultDate)
    {
        var owner = new User("viewer", "test", "test");
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var inventory = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent };
        ArrangeOwnedInventory(owner, inventory);
        var input = CreateResult(owner.Id, owner.Username, 1);
        input.GeneratedAt = defaultDate ? default : DateTime.UnixEpoch;
        var movie = new Movie { Id = input.Recommendations[0].ItemId, Path = "/media/item.mkv" };
        _libraryManagerMock.Setup(library => library.GetItemById(movie.Id)).Returns(movie);
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns(() =>
        {
            var replacement = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id };
            inventory.Add(replacement.Id, replacement);
            return Task.FromResult(new PlaylistCreationResult(replacement.Id.ToString()));
        });
        var files = new System.IO.Abstractions.TestingHelpers.MockFileSystem();
        var directory = Path.Join(_recoveryDirectory, "exposures");
        var history = new PlaylistExposureHistory(directory, files, files.File.WriteAllText);
        var service = CreateSut(libraryServices: new PlaylistLibraryServices(null, null) { ExposureHistory = history });
        var failed = await service.UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken);
        Assert.Equal(1, failed.PlaylistsFailed);
        _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()), Times.Never);
        Assert.Equal(incumbent.Id, Assert.Single(inventory.Keys));
        Assert.False(files.File.Exists(Path.Join(directory, owner.Id.ToString("N") + ".json")));
        input.GeneratedAt = DateTime.UtcNow;
        Assert.Equal(1, (await service.UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken)).PlaylistsCreated);
        Assert.Equal(input.GeneratedAt, new PlaylistExposureHistory(directory, files, files.File.WriteAllText).LastPublishedSelection(owner.Id)!.GeneratedAt);
    }

    [Theory]
    [InlineData("undated")]
    [InlineData("null-small")]
    [InlineData("null-large")]
    [InlineData("null-large-with-contrasts")]
    public async Task AnUnreadableLegacyPredictionReceiptOnlyPausesItsOwner(string damage)
    {
        ArgumentNullException.ThrowIfNull(damage);
        var broken = new User("broken", "test", "test");
        var healthy = new User("healthy", "test", "test");
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = broken.Id, Name = RecommendationPlaylistService.BuildPlaylistName(broken.Username) };
        var replacement = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = broken.Id };
        var inventory = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent, [replacement.Id] = replacement };
        ArrangeOwnedInventory(broken, inventory, hostPopulatesEntries: false);
        _userManagerMock.Setup(manager => manager.GetUsers()).Returns([broken, healthy]);
        _userManagerMock.Setup(manager => manager.GetUserById(healthy.Id)).Returns(healthy);
        var brokenInput = CreateResult(broken.Id, broken.Username, 1);
        var healthyInput = CreateResult(healthy.Id, healthy.Username, 1);
        var item = new Movie { Id = brokenInput.Recommendations[0].ItemId, Path = "/media/broken.mkv" };
        var available = new Movie { Id = healthyInput.Recommendations[0].ItemId, Path = "/media/healthy.mkv" };
        _libraryManagerMock.Setup(library => library.GetItemById(item.Id)).Returns(item);
        _libraryManagerMock.Setup(library => library.GetItemById(available.Id)).Returns(available);
        var epoch = new RecommendationResult { UserId = broken.Id, GeneratedAt = DateTime.UnixEpoch, Recommendations = brokenInput.Recommendations };
        var receipt = new PlaylistExposureHistory.Publication(replacement.Id, DateTime.UtcNow, [new(item.Id, 0, false)], [item.Id], epoch);
        var attempt = new PlaylistCreationJournal.Attempt(Guid.NewGuid(), broken.Id, System.Collections.Immutable.ImmutableArray.Create(incumbent.Id), replacement.Id, Marked: true)
        {
            ExposureRequired = true, Exposure = receipt
        };
        replacement.LinkedChildren = [LinkedChild.Create(item)];
        replacement.ProviderIds[RecommendationPlaylistService.ManagedOwnerProviderKey] = broken.Id.ToString("N");
        replacement.ProviderIds[RecommendationPlaylistService.CreationAttemptProviderKey] = attempt.Id.ToString("N");
        Directory.CreateDirectory(_recoveryDirectory);
        var path = Path.Join(_recoveryDirectory, broken.Id.ToString("N") + ".json");
        var stored = System.Text.Json.JsonSerializer.SerializeToNode(attempt, Jellyfin.Plugin.JellyfinHelper.Services.JsonDefaults.Options)!;
        if (damage != "undated")
        {
            var selection = stored["exposure"]!["selection"]!;
            selection["generatedAt"] = brokenInput.GeneratedAt;
            selection["recommendations"] = null;
            if (damage.StartsWith("null-large", StringComparison.Ordinal)) selection["userName"] = new string('x', 20 * 1024);
            if (damage == "null-large-with-contrasts") selection["trainingContrasts"] = System.Text.Json.JsonSerializer.SerializeToNode(new[] { CreateRichPredictionItem(1, brokenInput.GeneratedAt) }, Jellyfin.Plugin.JellyfinHelper.Services.JsonDefaults.Options);
        }

        var legacy = stored.ToJsonString();
        File.WriteAllText(path, legacy);
        var restored = new PlaylistCreationJournal(_recoveryDirectory).Get(broken.Id)!;
        Assert.Equal(attempt.Id, restored.Id);
        Assert.False(restored.Exposure!.Prediction!.IsReadable(broken.Id));
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns((PlaylistCreationRequest request) =>
        {
            var created = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = request.UserId, LinkedChildren = [LinkedChild.Create(available)] };
            inventory.Add(created.Id, created);
            return Task.FromResult(new PlaylistCreationResult(created.Id.ToString()));
        });
        var service = CreateSut(libraryServices: new PlaylistLibraryServices(null, null) { ExposureHistory = new PlaylistExposureHistory() });
        var sync = await service.UpdatePlaylistsForAllUsersAsync([brokenInput, healthyInput], TestContext.Current.CancellationToken);
        Assert.Equal(1, sync.PlaylistsFailed);
        Assert.Equal(1, sync.PlaylistsCreated);
        _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.Is<PlaylistCreationRequest>(request => request.UserId == broken.Id)), Times.Never);
        _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.Is<PlaylistCreationRequest>(request => request.UserId == healthy.Id)), Times.Once);
        Assert.True(inventory.ContainsKey(incumbent.Id));
        Assert.True(inventory.ContainsKey(replacement.Id));
        Assert.Equal(legacy, File.ReadAllText(path));
    }

    [Fact]
    public async Task FreshCreationStillRejectsDuplicateHostLinksBeforePublication()
    {
        var owner = new User("viewer", "test", "test");
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var inventory = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent };
        ArrangeOwnedInventory(owner, inventory, hostPopulatesEntries: false);
        var input = CreateResult(owner.Id, owner.Username, 1);
        var movie = new Movie { Id = input.Recommendations[0].ItemId, Path = "/media/item.mkv" };
        _libraryManagerMock.Setup(library => library.GetItemById(movie.Id)).Returns(movie);
        MediaBrowser.Controller.Playlists.Playlist? replacement = null;
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns(() =>
        {
            replacement = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, LinkedChildren = [LinkedChild.Create(movie), LinkedChild.Create(movie)] };
            inventory.Add(replacement.Id, replacement);
            return Task.FromResult(new PlaylistCreationResult(replacement.Id.ToString()));
        });
        var history = new PlaylistExposureHistory();
        var sync = await CreateSut(libraryServices: new PlaylistLibraryServices(null, null) { ExposureHistory = history }).UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken);
        Assert.Equal(1, sync.PlaylistsFailed);
        Assert.Equal(0, sync.PlaylistsCreated);
        Assert.True(inventory.ContainsKey(incumbent.Id));
        Assert.NotNull(replacement);
        Assert.False(replacement.ProviderIds.ContainsKey(RecommendationPlaylistService.ManagedOwnerProviderKey));
        Assert.Equal(0, history.CapturePenalties(owner.Id, [new(movie.Id, 0, false)])[movie.Id]);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FreshReplacementRejectsSameCountDuplicatesButKeepsValidPartialHostOrder(bool duplicate)
    {
        var owner = new User("viewer", "test", "test");
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var inventory = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent };
        ArrangeOwnedInventory(owner, inventory, hostPopulatesEntries: false);
        var input = CreateResult(owner.Id, owner.Username, 3);
        var movies = input.Recommendations.Select(item => new Movie { Id = item.ItemId, Path = "/media/" + item.ItemId + ".mkv" }).ToArray();
        foreach (var movie in movies) _libraryManagerMock.Setup(library => library.GetItemById(movie.Id)).Returns(movie);
        var persisted = duplicate ? new[] { movies[0], movies[0], movies[1] } : new[] { movies[2], movies[0] };
        MediaBrowser.Controller.Playlists.Playlist? replacement = null;
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns(() =>
        {
            replacement = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, LinkedChildren = persisted.Select(movie => LinkedChild.Create(movie)).ToArray() };
            inventory.Add(replacement.Id, replacement);
            return Task.FromResult(new PlaylistCreationResult(replacement.Id.ToString()));
        });
        var history = new PlaylistExposureHistory();
        var sync = await CreateSut(libraryServices: new PlaylistLibraryServices(null, null) { ExposureHistory = history }).UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken);
        Assert.Equal(duplicate ? 1 : 0, sync.PlaylistsFailed);
        Assert.Equal(duplicate ? 0 : 1, sync.PlaylistsCreated);
        Assert.NotNull(replacement);
        if (duplicate)
        {
            Assert.True(inventory.ContainsKey(incumbent.Id));
            Assert.False(replacement.ProviderIds.ContainsKey(RecommendationPlaylistService.ManagedOwnerProviderKey));
            Assert.All(history.CapturePenalties(owner.Id, movies.Select(movie => new PlaylistExposureHistory.Title(movie.Id, 0, false)).ToArray()).Values, penalty => Assert.Equal(0, penalty));
        }
        else
        {
            Assert.Equal(2, sync.TotalItemsAdded);
            Assert.Equal(persisted.Select(movie => movie.Id), history.LastPublishedSelection(owner.Id)!.Recommendations.Select(item => item.ItemId));
        }
    }

    [Theory]
    [InlineData("journal", "empty")]
    [InlineData("journal", "shorter")]
    [InlineData("journal", "identity")]
    [InlineData("journal", "read-failure")]
    [InlineData("journal", "unchanged")]
    [InlineData("inventory", "empty")]
    [InlineData("fallback", "empty")]
    public async Task ReplayCleanupUsesMembershipAfterJournalAndAtTheActualDeletionBoundary(string phase, string edit)
    {
        var owner = new User("viewer", "test", "test");
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        incumbent.ProviderIds[RecommendationPlaylistService.ManagedOwnerProviderKey] = owner.Id.ToString("N");
        var inventory = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent };
        ArrangeOwnedInventory(owner, inventory, hostPopulatesEntries: false);
        var input = CreateResult(owner.Id, owner.Username, 2);
        var movies = input.Recommendations.Select(item => new Movie { Id = item.ItemId, Path = "/media/" + item.ItemId + ".mkv" }).ToArray();
        foreach (var movie in movies) _libraryManagerMock.Setup(library => library.GetItemById(movie.Id)).Returns(movie);
        var replay = new ReplayCleanupScenario(phase, edit, inventory, incumbent.Id);
        var linked = new Mock<ILinkedChildrenService>();
        linked.Setup(store => store.GetLinkedChildrenIds(It.IsAny<Guid>(), It.IsAny<int>())).Returns((Guid id, int _) => replay.ReadLinks(id));
        _libraryManagerMock.Setup(library => library.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(replay.ReadInventory);
        _libraryManagerMock.Setup(library => library.DeleteItem(incumbent, It.Is<DeleteOptions>(options => options.DeleteFileLocation))).Callback(replay.DeleteIncumbent);
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns(() =>
        {
            replay.Replacement = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, LinkedChildren = movies.Select(movie => LinkedChild.Create(movie)).ToArray() };
            inventory.Add(replay.Replacement.Id, replay.Replacement);
            return Task.FromResult(new PlaylistCreationResult(replay.Replacement.Id.ToString()));
        });
        var files = new System.IO.Abstractions.TestingHelpers.MockFileSystem();
        var directory = Path.Join(_recoveryDirectory, "exposures");
        var failWrite = true;
        var history = new PlaylistExposureHistory(directory, files, (path, text) =>
        {
            if (failWrite && path.EndsWith(".pending", StringComparison.Ordinal)) throw new IOException("exposure receipt write unavailable");
            files.File.WriteAllText(path, text);
        });
        var first = CreateSut(libraryServices: new PlaylistLibraryServices(null, null) { ExposureHistory = history, LinkedChildren = linked.Object });
        Assert.Equal(1, (await first.UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken)).PlaylistsFailed);
        replay.Armed = true;
        var restored = new PlaylistExposureHistory(directory, files, files.File.WriteAllText);
        var restarted = CreateSut(libraryServices: new PlaylistLibraryServices(null, null) { ExposureHistory = restored, LinkedChildren = linked.Object }, delete: replay.AfterJournalDelete);
        var sync = await restarted.UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken);
        Assert.Equal(edit == "read-failure" ? 1 : 0, sync.PlaylistsFailed);
        var viable = edit is "unchanged" or "shorter";
        Assert.Equal(viable ? 1 : 0, sync.PlaylistsCreated);
        Assert.Equal(viable ? replay.Replacement!.LinkedChildren.Length : 0, sync.TotalItemsAdded);
        Assert.Equal(!viable, inventory.ContainsKey(incumbent.Id));
        _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()), Times.Once);
        Assert.Equal(input.Recommendations.Select(item => item.ItemId), restored.LastPublishedSelection(owner.Id)!.Recommendations.Select(item => item.ItemId));
        if (phase == "fallback") _libraryManagerMock.Verify(library => library.DeleteItem(incumbent, It.Is<DeleteOptions>(options => !options.DeleteFileLocation)), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeliveryIsRecheckedAfterReceiptLibraryReadsAndChangedBackfillIsReadmitted(bool backfill)
    {
        var owner = new User("viewer", "test", "test");
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var inventory = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent };
        ArrangeOwnedInventory(owner, inventory, hostPopulatesEntries: false);
        var movies = Enumerable.Range(0, backfill ? 2 : 1).Select(index => new Movie { Id = Guid.NewGuid(), Path = "/media/" + index + ".mkv", InheritedParentalRatingValue = 0 }).ToArray();
        var journalEntered = false;
        var reads = 0;
        var played = false;
        foreach (var movie in movies) _libraryManagerMock.Setup(library => library.GetItemById(movie.Id)).Returns(() =>
        {
            if (journalEntered && movie.Id == movies[0].Id && ++reads == 2) played = true;
            return movie;
        });
        _libraryManagerMock.Setup(library => library.GetItemIds(It.IsAny<InternalItemsQuery>())).Returns(movies.Select(movie => movie.Id).ToArray());
        var data = new Mock<IUserDataManager>();
        data.Setup(store => store.GetUserData(owner, It.IsAny<BaseItem>())).Returns((User _, BaseItem item) => new UserItemData { Key = "playback", Played = played && item.Id == movies[0].Id });
        var pool = movies.Select((movie, index) => new RecommendedItem { ItemId = movie.Id, ItemType = "Movie", Score = .9 - (index * .1) }).ToArray();
        var input = new RecommendationResult { UserId = owner.Id, UserName = owner.Username, Recommendations = [pool[0]], PlaylistCandidates = backfill ? pool : null, PlaylistSelectionSeed = 1 };
        Guid[]? delivered = null;
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns((PlaylistCreationRequest request) =>
        {
            delivered = request.ItemIdList.ToArray();
            var replacement = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, LinkedChildren = delivered.Select(id => LinkedChild.Create(movies.Single(movie => movie.Id == id))).ToArray() };
            inventory.Add(replacement.Id, replacement);
            return Task.FromResult(new PlaylistCreationResult(replacement.Id.ToString()));
        });
        var history = new PlaylistExposureHistory();
        var service = CreateSut(data.Object, new PlaylistLibraryServices(null, null) { ExposureHistory = history }, write: (path, text) =>
        {
            Jellyfin.Plugin.JellyfinHelper.Services.Common.AtomicFile.WriteAllText(path, text);
            if (path.EndsWith(".json", StringComparison.Ordinal) && System.Text.Json.Nodes.JsonNode.Parse(text)!["returnedId"] is null) journalEntered = true;
        });
        var sync = await service.UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken);
        Assert.True(played);
        Assert.Equal(0, sync.PlaylistsFailed);
        Assert.Equal(backfill ? 1 : 0, sync.PlaylistsCreated);
        if (backfill)
        {
            Assert.Equal(movies[1].Id, Assert.Single(delivered!));
            Assert.Equal(movies[1].Id, Assert.Single(history.LastPublishedSelection(owner.Id)!.Recommendations).ItemId);
        }
        else
        {
            _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()), Times.Never);
        }

        Assert.Equal(0, history.CapturePenalties(owner.Id, [new(movies[0].Id, 0, false)])[movies[0].Id]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FreshPublicationCannotSupersedeItsIncumbentAfterCompletionOrInventoryEmptiesItsLinks(bool duringInventory)
    {
        var owner = new User("viewer", "test", "test");
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var inventory = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent };
        ArrangeOwnedInventory(owner, inventory, hostPopulatesEntries: false);
        var input = CreateResult(owner.Id, owner.Username, 1);
        var movie = new Movie { Id = input.Recommendations[0].ItemId, Path = "/media/item.mkv" };
        _libraryManagerMock.Setup(library => library.GetItemById(movie.Id)).Returns(movie);
        MediaBrowser.Controller.Playlists.Playlist? replacement = null;
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns(() =>
        {
            replacement = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, LinkedChildren = [LinkedChild.Create(movie)] };
            inventory.Add(replacement.Id, replacement);
            return Task.FromResult(new PlaylistCreationResult(replacement.Id.ToString()));
        });
        _libraryManagerMock.Setup(library => library.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) =>
        {
            if (duringInventory && query.User is not null && replacement is not null) replacement.LinkedChildren = [];
            return inventory.Values.Cast<BaseItem>().ToArray();
        });
        var history = new PlaylistExposureHistory();
        var service = CreateSut(libraryServices: new PlaylistLibraryServices(null, null) { ExposureHistory = history }, delete: path =>
        {
            File.Delete(path);
            if (!duringInventory && replacement is not null) replacement.LinkedChildren = [];
        });
        var sync = await service.UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken);
        Assert.Equal(0, sync.PlaylistsCreated);
        Assert.Equal(0, sync.TotalItemsAdded);
        Assert.True(inventory.ContainsKey(incumbent.Id));
        Assert.Equal(movie.Id, Assert.Single(history.LastPublishedSelection(owner.Id)!.Recommendations).ItemId);
    }

    [Theory]
    [InlineData("unchanged")]
    [InlineData("foreign-owner")]
    [InlineData("copied-markers")]
    [InlineData("missing")]
    [InlineData("lookup-failure")]
    [InlineData("held-id")]
    [InlineData("lookup-membership")]
    [InlineData("lookup-owner")]
    [InlineData("lookup-cancel")]
    public async Task CleanupDiscardsMembershipWhenTheCurrentReplacementChangesDuringTheRead(string change)
    {
        var owner = new User("viewer", "test", "test");
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var inventory = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent };
        ArrangeOwnedInventory(owner, inventory, hostPopulatesEntries: false);
        var input = CreateResult(owner.Id, owner.Username, 1);
        var movie = new Movie { Id = input.Recommendations[0].ItemId, Path = "/media/item.mkv" };
        var currentRead = new ReplacementReadScenario(owner.Id, inventory, movie, change);
        _libraryManagerMock.Setup(library => library.GetItemById(It.IsAny<Guid>())).Returns(currentRead.ReadItem);
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns(() =>
        {
            currentRead.Replacement = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, LinkedChildren = [LinkedChild.Create(movie)] };
            inventory.Add(currentRead.Replacement.Id, currentRead.Replacement);
            return Task.FromResult(new PlaylistCreationResult(currentRead.Replacement.Id.ToString()));
        });
        var linked = new Mock<ILinkedChildrenService>();
        linked.Setup(store => store.GetLinkedChildrenIds(It.IsAny<Guid>(), It.IsAny<int>())).Returns((Guid id, int _) => currentRead.ReadLinks(id));
        var history = new PlaylistExposureHistory();
        var service = CreateSut(libraryServices: new PlaylistLibraryServices(null, null) { ExposureHistory = history, LinkedChildren = linked.Object }, delete: path =>
        {
            File.Delete(path);
            currentRead.Armed = true;
        });
        if (change == "lookup-cancel")
        {
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => service.UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken));
            Assert.True(inventory.ContainsKey(incumbent.Id));
            _libraryManagerMock.Verify(library => library.DeleteItem(incumbent, It.IsAny<DeleteOptions>()), Times.Never);
            return;
        }

        var sync = await service.UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken);
        Assert.Equal(change == "lookup-failure" ? 1 : 0, sync.PlaylistsFailed);
        Assert.Equal(change == "unchanged" ? 1 : 0, sync.PlaylistsCreated);
        Assert.Equal(change != "unchanged", inventory.ContainsKey(incumbent.Id));
        if (change != "unchanged") _libraryManagerMock.Verify(library => library.DeleteItem(incumbent, It.IsAny<DeleteOptions>()), Times.Never);
        Assert.Equal(movie.Id, Assert.Single(history.LastPublishedSelection(owner.Id)!.Recommendations).ItemId);
    }

    [Theory]
    [InlineData("membership", false)]
    [InlineData("lookup", false)]
    [InlineData("blocked", false)]
    [InlineData("membership", true)]
    [InlineData("lookup", true)]
    [InlineData("blocked", true)]
    [InlineData("cancel", false)]
    [InlineData("cancel", true)]
    public async Task ConfirmedIncumbentDeletionIsCountedBeforeAnyLaterCleanupFailure(string failure, bool replay)
    {
        var owner = new User("viewer", "test", "test");
        var first = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var second = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = first.Name };
        var inventory = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [first.Id] = first, [second.Id] = second };
        ArrangeOwnedInventory(owner, inventory, hostPopulatesEntries: false);
        var input = CreateResult(owner.Id, owner.Username, 1);
        var movie = new Movie { Id = input.Recommendations[0].ItemId, Path = "/media/item.mkv" };
        var cleanupFailure = new LaterCleanupFailure(failure, inventory, first.Id, movie);
        _libraryManagerMock.Setup(library => library.GetItemById(It.IsAny<Guid>())).Returns(cleanupFailure.ReadItem);
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns(() =>
        {
            cleanupFailure.Replacement = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, LinkedChildren = [LinkedChild.Create(movie)] };
            inventory.Add(cleanupFailure.Replacement.Id, cleanupFailure.Replacement);
            return Task.FromResult(new PlaylistCreationResult(cleanupFailure.Replacement.Id.ToString()));
        });
        var linked = new Mock<ILinkedChildrenService>();
        linked.Setup(store => store.GetLinkedChildrenIds(It.IsAny<Guid>(), It.IsAny<int>())).Returns((Guid id, int _) => cleanupFailure.ReadLinks(id));
        var files = new System.IO.Abstractions.TestingHelpers.MockFileSystem();
        var directory = Path.Join(_recoveryDirectory, "progress-exposures");
        var firstWriteFails = replay;
        var history = new PlaylistExposureHistory(directory, files, (path, text) =>
        {
            if (firstWriteFails && path.EndsWith(".pending", StringComparison.Ordinal)) throw new IOException("original publication awaiting replay");
            files.File.WriteAllText(path, text);
        });
        var service = CreateSut(libraryServices: new PlaylistLibraryServices(null, null) { ExposureHistory = history, LinkedChildren = linked.Object });
        if (replay)
        {
            Assert.Equal(1, (await service.UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken)).PlaylistsFailed);
            firstWriteFails = false;
            service = CreateSut(libraryServices: new PlaylistLibraryServices(null, null) { ExposureHistory = new PlaylistExposureHistory(directory, files, files.File.WriteAllText), LinkedChildren = linked.Object });
        }

        var sync = new PlaylistSyncResult();
        var pending = Assert.IsType<Task>(typeof(RecommendationPlaylistService).GetMethod("SyncEnabledUserPlaylistAsync", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(service, [input, sync, TestContext.Current.CancellationToken]), exactMatch: false);
        if (failure == "cancel") await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending);
        else await pending;
        Assert.Equal(failure is "blocked" or "cancel" ? 0 : 1, sync.PlaylistsFailed);
        Assert.Equal(1, sync.OldPlaylistsRemoved);
        Assert.False(inventory.ContainsKey(first.Id));
        Assert.True(inventory.ContainsKey(second.Id));
        _libraryManagerMock.Verify(library => library.DeleteItem(first, It.IsAny<DeleteOptions>()), Times.Once);
        _libraryManagerMock.Verify(library => library.DeleteItem(second, It.IsAny<DeleteOptions>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ContinuousReceiptReadChangesAreBoundedAndNeverAuthorizeHostCreation(bool exhausted)
    {
        var owner = new User("viewer", "test", "test");
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var inventory = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent };
        ArrangeOwnedInventory(owner, inventory, hostPopulatesEntries: false);
        var movies = Enumerable.Range(0, exhausted ? 3 : 4).Select(index => new Movie { Id = Guid.NewGuid(), Path = "/media/" + index + ".mkv", InheritedParentalRatingValue = 0 }).ToArray();
        var reads = movies.ToDictionary(movie => movie.Id, _ => 0);
        var played = new HashSet<Guid>();
        var entered = false;
        foreach (var movie in movies) _libraryManagerMock.Setup(library => library.GetItemById(movie.Id)).Returns(() =>
        {
            if (entered && ++reads[movie.Id] == 2) played.Add(movie.Id);
            return movie;
        });
        _libraryManagerMock.Setup(library => library.GetItemIds(It.IsAny<InternalItemsQuery>())).Returns(movies.Select(movie => movie.Id).ToArray());
        var data = new Mock<IUserDataManager>();
        data.Setup(store => store.GetUserData(owner, It.IsAny<BaseItem>())).Returns((User _, BaseItem item) => new UserItemData { Key = "playback", Played = played.Contains(item.Id) });
        var pool = movies.Select((movie, index) => new RecommendedItem { ItemId = movie.Id, ItemType = "Movie", Score = .9 - (index * .02) }).ToArray();
        var input = new RecommendationResult { UserId = owner.Id, UserName = owner.Username, Recommendations = [pool[0]], PlaylistCandidates = pool, PlaylistSelectionSeed = 1 };
        var service = CreateSut(data.Object, new PlaylistLibraryServices(null, null) { ExposureHistory = new PlaylistExposureHistory() }, write: (path, text) =>
        {
            Jellyfin.Plugin.JellyfinHelper.Services.Common.AtomicFile.WriteAllText(path, text);
            if (path.EndsWith(".json", StringComparison.Ordinal) && System.Text.Json.Nodes.JsonNode.Parse(text)!["returnedId"] is null) entered = true;
        });
        var sync = await service.UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken);
        Assert.Equal(exhausted ? 0 : 1, sync.PlaylistsFailed);
        Assert.Equal(0, sync.PlaylistsCreated);
        Assert.Equal(!exhausted, inventory.ContainsKey(incumbent.Id));
        _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()), Times.Never);
        Assert.Equal(3, played.Count);
        Assert.True(reads.Values.Sum() < 40);
    }

    [Fact]
    public async Task CurrentMembershipReadFailureCannotBlockHistoricalReplayOrTriggerAnotherCreation()
    {
        var owner = new User("viewer", "test", "test");
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var inventory = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent };
        ArrangeOwnedInventory(owner, inventory, hostPopulatesEntries: false);
        var input = CreateResult(owner.Id, owner.Username, 1);
        var movie = new Movie { Id = input.Recommendations[0].ItemId, Path = "/media/item.mkv" };
        _libraryManagerMock.Setup(library => library.GetItemById(movie.Id)).Returns(movie);
        var creates = 0;
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns(() =>
        {
            creates++;
            var replacement = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, LinkedChildren = [LinkedChild.Create(movie)] };
            inventory.Add(replacement.Id, replacement);
            return Task.FromResult(new PlaylistCreationResult(replacement.Id.ToString()));
        });
        var readFails = false;
        var linked = new Mock<ILinkedChildrenService>();
        linked.Setup(store => store.GetLinkedChildrenIds(It.IsAny<Guid>(), It.IsAny<int>())).Returns((Guid id, int _) => readFails ? throw new IOException("current membership unavailable") : inventory[id].LinkedChildren.Select(child => child.ItemId!.Value).ToArray());
        var files = new System.IO.Abstractions.TestingHelpers.MockFileSystem();
        var directory = Path.Join(_recoveryDirectory, "exposures");
        var clock = new PublicationClock(DateTime.UtcNow);
        var writeFails = false;
        var history = new PlaylistExposureHistory(directory, files, (path, text) =>
        {
            if (writeFails && path.EndsWith(".pending", StringComparison.Ordinal)) throw new IOException("pending receipt cannot reach disk");
            files.File.WriteAllText(path, text);
        }) { Clock = clock };
        history.RecordPublished(owner.Id, Guid.NewGuid(), [new(Guid.NewGuid(), 0, false)]);
        writeFails = true;
        var service = CreateSut(libraryServices: new PlaylistLibraryServices(null, null) { ExposureHistory = history, LinkedChildren = linked.Object });
        Assert.Equal(1, (await service.UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken)).PlaylistsFailed);
        clock.Now = clock.Now.AddDays(7);
        readFails = true;
        var restored = new PlaylistExposureHistory(directory, files, files.File.WriteAllText) { Clock = clock };
        var restarted = CreateSut(libraryServices: new PlaylistLibraryServices(null, null) { ExposureHistory = restored, LinkedChildren = linked.Object });
        Assert.Equal(1, (await restarted.UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken)).PlaylistsFailed);
        Assert.Equal(.175, new PlaylistExposureHistory(directory, files, files.File.WriteAllText) { Clock = clock }.CapturePenalties(owner.Id, [new(movie.Id, 0, false)])[movie.Id], 12);
        Assert.True(new PlaylistCreationJournal(_recoveryDirectory).Get(owner.Id)!.ExposureCommitted);
        Assert.True(inventory.ContainsKey(incumbent.Id));
        readFails = false;
        Assert.Equal(1, (await restarted.UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken)).PlaylistsCreated);
        Assert.Equal(1, creates);
        Assert.False(inventory.ContainsKey(incumbent.Id));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PredictionSnapshotsFollowVerifiedLinkedTitleOrderAndExcludeUnlinkedTitles(bool series)
    {
        var owner = Guid.NewGuid();
        var pool = Enumerable.Range(0, 3).Select(index => new RecommendedItem { ItemId = Guid.NewGuid(), ItemType = series ? "Series" : "Movie", Score = .9 - (index * .1) }).ToArray();
        var physical = pool.Select(item => series ? (BaseItem)new Series { Id = item.ItemId, Path = "/media/" + item.ItemId } : new Movie { Id = item.ItemId, Path = "/media/" + item.ItemId + ".mkv" }).ToDictionary(item => item.Id);
        var links = new[] { pool[1].ItemId, pool[0].ItemId };
        if (series)
        {
            links = links.Select(id =>
            {
                var episode = new Episode { Id = Guid.NewGuid(), SeriesId = id, Path = "/media/" + id + "/1.mkv" };
                physical.Add(episode.Id, episode);
                return episode.Id;
            }).ToArray();
        }

        _libraryManagerMock.Setup(library => library.GetItemById(It.IsAny<Guid>())).Returns((Guid id) => physical.GetValueOrDefault(id));
        var plan = new RecommendationResult { UserId = owner, Recommendations = [pool[0], pool[1]], PlaylistCandidates = pool };
        var service = CreateSut(libraryServices: new PlaylistLibraryServices(null, null) { ExposureHistory = new PlaylistExposureHistory() });
        var receipt = Assert.IsType<PlaylistExposureHistory.Publication>(typeof(RecommendationPlaylistService)
            .GetMethod("CapturePublication", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(service, [owner, Guid.NewGuid(), links, plan]));
        Assert.Equal(new[] { pool[1].ItemId, pool[0].ItemId }, receipt.Selection!.Recommendations.Select(item => item.ItemId));
        Assert.DoesNotContain(receipt.Selection.Recommendations, item => item.ItemId == pool[2].ItemId);
        Assert.Equal(new[] { pool[1].Score, pool[0].Score }, receipt.Selection.Recommendations.Select(item => item.Score));
    }

    [Theory]
    [InlineData("none", "denied", "")]
    [InlineData("resolve", "denied", "")]
    [InlineData("inventory", "denied", "")]
    [InlineData("journal", "denied", "")]
    [InlineData("journal", "played", "")]
    [InlineData("journal", "virtual", "")]
    [InlineData("journal", "parental", "")]
    [InlineData("journal", "excluded", "")]
    [InlineData("journal", "missing", "")]
    [InlineData("journal", "denied", "denied")]
    [InlineData("journal", "denied", "played")]
    [InlineData("journal", "denied", "virtual")]
    [InlineData("journal", "denied", "parental")]
    [InlineData("journal", "denied", "excluded")]
    public async Task LiveDeliveryBackfillsVacantSlotsWithoutDisplacingValidRerankedPicks(string phase, string boundary, string fallbackBoundary)
    {
        ArgumentNullException.ThrowIfNull(phase);
        ArgumentNullException.ThrowIfNull(boundary);
        ArgumentNullException.ThrowIfNull(fallbackBoundary);

        var owner = new User("viewer", "test", "test") { MaxParentalRatingScore = 6 };
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var inventory = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent };
        ArrangeOwnedInventory(owner, inventory, hostPopulatesEntries: false);
        var first = new Movie { Id = Guid.NewGuid(), Path = "/media/first.mkv", InheritedParentalRatingValue = 0 };
        var rotated = new Movie { Id = Guid.NewGuid(), Path = "/media/rotated.mkv", InheritedParentalRatingValue = 0 };
        var access = new DeliveryAccessChange(phase, boundary, fallbackBoundary, first, rotated, inventory);
        foreach (var movie in new[] { first, rotated }) _libraryManagerMock.Setup(library => library.GetItemById(movie.Id)).Returns(() => access.ReadMovie(movie));
        _libraryManagerMock.Setup(library => library.GetItemIds(It.IsAny<InternalItemsQuery>())).Returns(access.ReadIds);
        _libraryManagerMock.Setup(library => library.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(access.ReadItems);
        _libraryManagerMock.Setup(library => library.GetVirtualFolders()).Returns(
        [
            new MediaBrowser.Model.Entities.VirtualFolderInfo { Name = "Allowed", Locations = ["/media"] },
            new MediaBrowser.Model.Entities.VirtualFolderInfo { Name = "Restricted", Locations = ["/restricted"] }
        ]);
        var data = new Mock<IUserDataManager>();
        data.Setup(store => store.GetUserData(owner, It.IsAny<BaseItem>())).Returns((User _, BaseItem item) => new UserItemData
        {
            Key = "playback", Played = access.WasPlayed(item)
        });
        var config = new Mock<IPluginConfigurationService>();
        config.Setup(value => value.GetConfiguration()).Returns(new PluginConfiguration { ExcludedLibraries = "Restricted" });
        var original = new RecommendedItem { ItemId = first.Id, ItemType = "Movie", Score = .9, Genres = ["Action"] };
        var alternate = new RecommendedItem { ItemId = rotated.Id, ItemType = "Movie", Score = .84, Genres = ["Action"] };
        var input = new RecommendationResult { UserId = owner.Id, UserName = owner.Username, Recommendations = [original], PlaylistCandidates = [original, alternate], PlaylistSelectionSeed = 1 };
        var history = new PlaylistExposureHistory();
        history.RecordPublished(owner.Id, Guid.NewGuid(), [new(first.Id, 0, false)]);
        Guid[]? delivered = null;
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns((PlaylistCreationRequest request) =>
        {
            delivered = request.ItemIdList.ToArray();
            var replacement = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, LinkedChildren = delivered.Select(id => LinkedChild.Create(access.PhysicalMovie(id))).ToArray() };
            inventory.Add(replacement.Id, replacement);
            return Task.FromResult(new PlaylistCreationResult(replacement.Id.ToString()));
        });
        var service = CreateSut(data.Object, new PlaylistLibraryServices(config.Object, null) { ExposureHistory = history }, write: (path, text) =>
        {
            Jellyfin.Plugin.JellyfinHelper.Services.Common.AtomicFile.WriteAllText(path, text);
            access.JournalWritten(path, text);
        });
        var sync = await service.UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken);
        Assert.Equal(0, sync.PlaylistsFailed);
        if (fallbackBoundary.Length == 0)
        {
            Assert.Equal(1, sync.PlaylistsCreated);
            var expected = phase == "none" ? rotated.Id : first.Id;
            Assert.Equal(expected, Assert.Single(delivered!));
            Assert.Equal(expected, Assert.Single(history.LastPublishedSelection(owner.Id)!.Recommendations).ItemId);
        }
        else
        {
            Assert.Equal(0, sync.PlaylistsCreated);
            _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()), Times.Never);
        }

        Assert.Equal(first.Id, Assert.Single(input.Recommendations).ItemId);
        Assert.Equal(.9, original.Score);
        Assert.Equal(.84, alternate.Score);
        if (phase != "none") Assert.Equal(0, history.CapturePenalties(owner.Id, [new(rotated.Id, 0, false)])[rotated.Id]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExposureAdmissionUsesTheFinalExpandedDeliveryListBeforeAnyHostCreation(bool oversized)
    {
        const int maximum = 256 * 1024;
        var owner = new User("viewer", "test", "test");
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var inventory = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent };
        ArrangeOwnedInventory(owner, inventory, hostPopulatesEntries: false);
        var first = new Movie { Id = Guid.NewGuid(), Path = "/media/first.mkv", InheritedParentalRatingValue = 0, ProviderIds = new() { ["Tmdb"] = "9737", ["TmdbCollection"] = "14890" } };
        var copies = Enumerable.Range(0, 2).Select(index => new Movie { Id = Guid.NewGuid(), Path = "/media/copy-" + index + ".mkv", InheritedParentalRatingValue = 0, ProviderIds = new() { ["Tmdb"] = "8961", ["TmdbCollection"] = "14890" } }).ToArray();
        var movies = copies.Prepend(first).ToDictionary(movie => movie.Id);
        foreach (var movie in movies.Values) _libraryManagerMock.Setup(library => library.GetItemById(movie.Id)).Returns(movie);
        _libraryManagerMock.Setup(library => library.GetItemIds(It.IsAny<InternalItemsQuery>())).Returns(movies.Keys.ToArray());
        _libraryManagerMock.Setup(library => library.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => MovieAndPlaylistCatalog(query, movies.Values, inventory));
        var completed = false;
        var expandedPlaybackReads = new HashSet<Guid>();
        var data = new Mock<IUserDataManager>();
        data.Setup(store => store.GetUserData(owner, It.IsAny<BaseItem>())).Returns((User _, BaseItem item) =>
        {
            if (completed && copies.Any(copy => copy.Id == item.Id)) expandedPlaybackReads.Add(item.Id);
            return new UserItemData { Key = "sequence", Played = completed && item.Id == first.Id };
        });
        var clock = new PublicationClock(new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc));
        var plan = new RecommendationResult
        {
            UserId = owner.Id, UserName = owner.Username, GeneratedAt = clock.Now.AddMinutes(-1),
            Recommendations = new Collection<RecommendedItem>(copies.Select(movie => new RecommendedItem { ItemId = movie.Id, ItemType = "Movie", TmdbId = 8961, Score = .9 }).ToArray()), TrainingContrasts = []
        };
        var attempt = new PlaylistCreationJournal.Attempt(Guid.NewGuid(), owner.Id, System.Collections.Immutable.ImmutableArray.Create(incumbent.Id));
        var history = new PlaylistExposureHistory { Clock = clock };
        var service = CreateSut(data.Object, new PlaylistLibraryServices(null, null) { ExposureHistory = history }, write: (path, text) =>
        {
            Jellyfin.Plugin.JellyfinHelper.Services.Common.AtomicFile.WriteAllText(path, text);
            if (IsPreCreateJournalWrite(path, text)) completed = true;
        });
        PlaylistExposureHistory.Publication Capture(Guid[] ids) => Assert.IsType<PlaylistExposureHistory.Publication>(typeof(RecommendationPlaylistService)
            .GetMethod("CapturePublication", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(service, [owner.Id, attempt.Id, ids, plan]));
        var one = Capture([first.Id]);
        var prototype = attempt with { ReturnedId = attempt.Id, Marked = true, ExposureRequired = true, ExposureCommitted = true, Exposure = one };
        var bytes = System.Text.Encoding.UTF8.GetByteCount(System.Text.Json.JsonSerializer.Serialize(prototype, Jellyfin.Plugin.JellyfinHelper.Services.JsonDefaults.Options));
        var two = Capture(copies.Select(movie => movie.Id).ToArray());
        var expandedBytes = System.Text.Encoding.UTF8.GetByteCount(System.Text.Json.JsonSerializer.Serialize(prototype with { Exposure = two }, Jellyfin.Plugin.JellyfinHelper.Services.JsonDefaults.Options));
        Assert.True(expandedBytes > bytes);
        plan.Recommendations[0].Name = oversized ? new string('x', maximum - bytes - Math.Max(1, (expandedBytes - bytes) / 2)) : "small admitted prediction";
        one = Capture([first.Id]);
        two = Capture(copies.Select(movie => movie.Id).ToArray());
        prototype = prototype with { Exposure = one };
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(System.Text.Json.JsonSerializer.Serialize(prototype, Jellyfin.Plugin.JellyfinHelper.Services.JsonDefaults.Options)) <= maximum);
        Assert.Equal(oversized, System.Text.Encoding.UTF8.GetByteCount(System.Text.Json.JsonSerializer.Serialize(prototype with { Exposure = two }, Jellyfin.Plugin.JellyfinHelper.Services.JsonDefaults.Options)) > maximum);
        Guid[]? delivered = null;
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns((PlaylistCreationRequest request) =>
        {
            delivered = request.ItemIdList.ToArray();
            var replacement = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, LinkedChildren = request.ItemIdList.Select(id => LinkedChild.Create(movies[id])).ToArray() };
            inventory.Add(replacement.Id, replacement);
            return Task.FromResult(new PlaylistCreationResult(replacement.Id.ToString()));
        });
        var sync = await service.UpdatePlaylistsForAllUsersAsync([plan], TestContext.Current.CancellationToken);
        Assert.Equal(copies.Select(copy => copy.Id).Order(), expandedPlaybackReads.Order());
        Assert.Equal(oversized ? 1 : 0, sync.PlaylistsFailed);
        Assert.Equal(oversized ? 0 : 1, sync.PlaylistsCreated);
        if (oversized)
        {
            _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()), Times.Never);
            Assert.Equal(incumbent.Id, Assert.Single(inventory.Keys));
        }
        else
        {
            Assert.Equal(copies.Select(copy => copy.Id), delivered);
            Assert.Equal(copies.Select(copy => copy.Id), history.LastPublishedSelection(owner.Id)!.Recommendations.Select(item => item.ItemId));
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task BackfillRetainsOneVerifiedEpisodePerRecommendationOrigin(bool laterEpisodeLost, bool anotherTitleAvailable)
    {
        var owner = new User("viewer", "test", "test");
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var inventory = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent };
        ArrangeOwnedInventory(owner, inventory, hostPopulatesEntries: false);
        // The series must resolve before the journal changes playback state so this exercises retention, not a newly selected origin.
        var series = new Series { Id = Guid.Parse("00000000-0000-0000-0000-000000000001"), Path = "/media/show" };
        var earlier = new Episode { Id = Guid.Parse("00000000-0000-0000-0000-000000000003"), SeriesId = series.Id, Path = "/media/show/1.mkv", ParentIndexNumber = 1, IndexNumber = 1 };
        var later = new Episode { Id = Guid.Parse("00000000-0000-0000-0000-000000000004"), SeriesId = series.Id, Path = "/media/show/2.mkv", ParentIndexNumber = 1, IndexNumber = 2 };
        var lostMovie = new Movie { Id = Guid.Parse("00000000-0000-0000-0000-000000000008"), Path = "/media/lost.mkv" };
        var fallbackMovie = new Movie { Id = Guid.Parse("00000000-0000-0000-0000-000000000009"), Path = "/media/fallback.mkv" };
        var physical = new BaseItem[] { series, earlier, later, lostMovie, fallbackMovie }.ToDictionary(item => item.Id);
        var changed = false;
        _libraryManagerMock.Setup(library => library.GetItemById(It.IsAny<Guid>())).Returns((Guid id) => physical.GetValueOrDefault(id) ?? inventory.GetValueOrDefault(id));
        _libraryManagerMock.Setup(library => library.GetItemIds(It.IsAny<InternalItemsQuery>())).Returns(physical.Keys.ToArray());
        _libraryManagerMock.Setup(library => library.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) =>
        {
            if (query.IncludeItemTypes.Contains(BaseItemKind.Playlist)) return inventory.Values.Cast<BaseItem>().ToArray();
            return query.IncludeItemTypes.Contains(BaseItemKind.Episode) ? [earlier, later] : [];
        });
        var data = new Mock<IUserDataManager>();
        data.Setup(store => store.GetUserData(owner, It.IsAny<BaseItem>())).Returns((User _, BaseItem item) =>
        {
            var played = item.Id switch
            {
                var id when id == earlier.Id => !changed,
                var id when id == lostMovie.Id => changed,
                var id when id == later.Id => changed && laterEpisodeLost,
                _ => item.Id == fallbackMovie.Id && !anotherTitleAvailable
            };
            return new UserItemData { Key = "playback", Played = played };
        });
        var pool = new BaseItem[] { series, lostMovie, fallbackMovie }.Select(item => new RecommendedItem { ItemId = item.Id, ItemType = item is Series ? "Series" : "Movie", Score = .9 }).ToArray();
        var plan = new RecommendationResult { UserId = owner.Id, UserName = owner.Username, Recommendations = [pool[0], pool[1]], PlaylistCandidates = pool };
        Guid[]? delivered = null;
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns((PlaylistCreationRequest request) =>
        {
            delivered = request.ItemIdList.ToArray();
            var replacement = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, LinkedChildren = delivered.Select(id => LinkedChild.Create(physical[id])).ToArray() };
            inventory.Add(replacement.Id, replacement);
            return Task.FromResult(new PlaylistCreationResult(replacement.Id.ToString()));
        });
        var service = CreateSut(data.Object, new PlaylistLibraryServices(null, null) { ExposureHistory = new PlaylistExposureHistory() }, write: (path, text) =>
        {
            Jellyfin.Plugin.JellyfinHelper.Services.Common.AtomicFile.WriteAllText(path, text);
            if (path.EndsWith(".json", StringComparison.Ordinal) && System.Text.Json.Nodes.JsonNode.Parse(text)!["returnedId"] is null) changed = true;
        });
        var sync = await service.UpdatePlaylistsForAllUsersAsync([plan], TestContext.Current.CancellationToken);
        Assert.Equal(0, sync.PlaylistsFailed);
        Assert.Equal(1, sync.PlaylistsCreated);
        Assert.Equal(anotherTitleAvailable ? 2 : 1, delivered!.Length);
        Assert.Equal(laterEpisodeLost ? earlier.Id : later.Id, Assert.Single(delivered, id => physical[id] is Episode));
        Assert.DoesNotContain(lostMovie.Id, delivered);
        Assert.Equal(anotherTitleAvailable, delivered.Contains(fallbackMovie.Id));
    }

    [Fact]
    public async Task PlaylistOnlyRotationPreservesGenericResultsAndActualPublishedPredictionSnapshots()
    {
        var user = Guid.NewGuid();
        var old = new RecommendedItem { ItemId = Guid.NewGuid(), Name = "old", ItemType = "Movie", Score = .90, Genres = ["Action"], ScoringFeatures = new Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring.CandidateFeatures { FeatureDerivationVersion = 3, GenreSimilarity = .9 } };
        var fresh = new RecommendedItem { ItemId = Guid.NewGuid(), Name = "fresh", ItemType = "Movie", Score = .84, Genres = ["Action"], ScoringFeatures = new Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring.CandidateFeatures { FeatureDerivationVersion = 3, GenreSimilarity = .8 } };
        var result = new RecommendationResult { UserId = user, UserName = "viewer", Recommendations = [old], PlaylistCandidates = [old, fresh] };
        SetupEnabledUsers([result]);
        SetupPlaylistQuery();
        var movies = new Dictionary<Guid, BaseItem> { [old.ItemId] = new Movie { Id = old.ItemId, Path = "/media/old.mkv" }, [fresh.ItemId] = new Movie { Id = fresh.ItemId, Path = "/media/fresh.mkv" } };
        foreach (var movie in movies.Values) _libraryManagerMock.Setup(library => library.GetItemById(movie.Id)).Returns(movie);
        Guid[]? actual = null;
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Callback((PlaylistCreationRequest request) => actual = request.ItemIdList.ToArray())
            .ReturnsAsync(() => new PlaylistCreationResult(Guid.NewGuid().ToString()));
        var history = new PlaylistExposureHistory();
        history.RecordPublished(user, Guid.NewGuid(), [new(old.ItemId, 0, false)]);
        var sync = await CreateSut(libraryServices: new PlaylistLibraryServices(null, null) { ExposureHistory = history }).UpdatePlaylistsForAllUsersAsync([result], TestContext.Current.CancellationToken);
        Assert.True(sync.PlaylistsCreated == 1, string.Join("\n", _pluginLogMock.Invocations.Select(invocation => string.Join(" ", invocation.Arguments))));
        Assert.Equal(fresh.ItemId, Assert.Single(actual!));
        Assert.Equal(old.ItemId, Assert.Single(result.Recommendations).ItemId);
        Assert.Equal(.90, old.Score);
        var published = Assert.Single(history.LastPublishedSelection(user)!.Recommendations);
        Assert.Equal(fresh.ItemId, published.ItemId);
        Assert.Equal(.84, published.Score);
        Assert.Equal(fresh.ScoringFeatures.ToVector(), published.ScoringFeatures!.ToVector());
    }

    [Fact]
    public void FinalPublicationSelectionRetainsDistinctCapturedTasteLanes()
    {
        var lane = Guid.NewGuid();
        var otherLane = Guid.NewGuid();
        var pool = Enumerable.Range(0, 5).Select(index => new RecommendedItem
        {
            ItemId = Guid.NewGuid(), ItemType = "Movie", Score = .90 - (index * .02), Genres = ["Action"],
            ScoringFeatures = new Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring.CandidateFeatures
            {
                FeatureDerivationVersion = 3, GenreSimilarity = .9, ContentFitSupport = .9, ContentTasteKey = index < 3 ? lane : otherLane
            }
        }).ToArray();
        var result = new RecommendationResult { UserId = Guid.NewGuid(), Recommendations = new Collection<RecommendedItem>(pool.Take(3).ToArray()), PlaylistCandidates = pool };
        var service = CreateSut(libraryServices: new PlaylistLibraryServices(null, null) { ExposureHistory = new PlaylistExposureHistory() });
        var selection = Assert.IsType<RecommendationResult>(typeof(RecommendationPlaylistService)
            .GetMethod("SelectPublication", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(service, [result]));
        Assert.Equal(pool[0].ItemId, selection.Recommendations[0].ItemId);
        Assert.Equal(pool[3].ItemId, selection.Recommendations[1].ItemId);
        Assert.Equal(3, selection.Recommendations.Count);
        Assert.Equal(pool.Take(3).Select(item => item.ItemId), result.Recommendations.Select(item => item.ItemId));
        Assert.Equal(pool[3].Score, selection.Recommendations[1].Score);
    }

    [Theory]
    [InlineData(.2, "Movie")]
    [InlineData(.8, "Series")]
    public void FinalPublicationSelectionKeepsTheCapturedPersonalMediaMix(double share, string expectedType)
    {
        var pool = new[] { "Movie", "Series" }.Select(type => new RecommendedItem { ItemId = Guid.NewGuid(), ItemType = type, Score = .9, Genres = ["Action"] }).ToArray();
        var result = new RecommendationResult { UserId = Guid.NewGuid(), Recommendations = [pool[0]], PlaylistCandidates = pool, PlaylistTargetSeriesShare = share, PlaylistSelectionSeed = 1 };
        var service = CreateSut(libraryServices: new PlaylistLibraryServices(null, null) { ExposureHistory = new PlaylistExposureHistory() });
        var selection = Assert.IsType<RecommendationResult>(typeof(RecommendationPlaylistService)
            .GetMethod("SelectPublication", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(service, [result]));
        Assert.Equal(expectedType, Assert.Single(selection.Recommendations).ItemType);
        Assert.Equal(.9, Assert.Single(selection.Recommendations).Score);
        Assert.Equal("Movie", Assert.Single(result.Recommendations).ItemType);
    }

    [Fact]
    public void RetainedInterestsUseOnlyOneAlreadyReservedPlaylistExplorationSlot()
    {
        var pool = Enumerable.Range(0, 6).Select(index => new RecommendedItem
        {
            ItemId = Guid.NewGuid(), ItemType = "Movie", Score = .9 - (index * .02), Genres = ["Action"],
            ScoringFeatures = new Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring.CandidateFeatures
            {
                FeatureDerivationVersion = 3, GenreSimilarity = .9, ContentFitSupport = index < 4 ? .9 : .2, ContentTasteKey = Guid.NewGuid()
            }
        }).ToArray();
        var result = new RecommendationResult { UserId = Guid.NewGuid(), Recommendations = new Collection<RecommendedItem>(pool.Take(3).ToArray()), PlaylistCandidates = pool, PlaylistSelectionSeed = 1 };
        var service = CreateSut(libraryServices: new PlaylistLibraryServices(null, null) { ExposureHistory = new PlaylistExposureHistory() });
        var selection = Assert.IsType<RecommendationResult>(typeof(RecommendationPlaylistService)
            .GetMethod("SelectPublication", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(service, [result]));
        Assert.Equal(3, selection.Recommendations.Count);
        Assert.All(selection.Recommendations.Take(2), item => Assert.True(item.ScoringFeatures!.ContentFitSupport >= .5));
        Assert.Equal(pool[4].ItemId, Assert.Single(selection.Recommendations, item => item.ScoringFeatures!.ContentFitSupport < .5).ItemId);
        Assert.Equal(pool[4].Score, selection.Recommendations[2].Score);
    }

    [Fact]
    public void PublicationAdmissionReservesTheLargestCommittedReceiptStateBeforeHostCreation()
    {
        const int maximum = 256 * 1024;
        var journal = new PlaylistCreationJournal(_recoveryDirectory);
        var owner = Guid.NewGuid();
        var attempt = journal.Begin(owner, new HashSet<Guid>(), requireExposure: true);
        var item = new RecommendedItem { ItemId = Guid.NewGuid(), ItemType = "Movie", Score = .9 };
        var selection = new RecommendationResult { UserId = owner, Recommendations = [item] };
        PlaylistExposureHistory.Publication Receipt() => new(attempt.Id, selection.GeneratedAt, [new(item.ItemId, 0, false)], [item.ItemId], selection);
        var receipt = Receipt();
        var prototype = attempt with { ReturnedId = receipt.Playlist, Marked = true, Exposure = receipt, ExposureRequired = true };
        var bytes = System.Text.Encoding.UTF8.GetByteCount(System.Text.Json.JsonSerializer.Serialize(prototype, Jellyfin.Plugin.JellyfinHelper.Services.JsonDefaults.Options));
        item.Name = new string('x', maximum - bytes);
        receipt = Receipt();
        prototype = prototype with { Exposure = receipt };
        Assert.Equal(maximum, System.Text.Encoding.UTF8.GetByteCount(System.Text.Json.JsonSerializer.Serialize(prototype, Jellyfin.Plugin.JellyfinHelper.Services.JsonDefaults.Options)));
        Assert.Throws<IOException>(() => journal.CheckExposureSize(owner, attempt.Id, receipt));
        var committedBytes = System.Text.Encoding.UTF8.GetByteCount(System.Text.Json.JsonSerializer.Serialize(prototype with { ExposureCommitted = true }, Jellyfin.Plugin.JellyfinHelper.Services.JsonDefaults.Options));
        item.Name = item.Name[..^(committedBytes - maximum)];
        receipt = Receipt();
        journal.CheckExposureSize(owner, attempt.Id, receipt);
        journal.RecordReturned(owner, attempt.Id, receipt.Playlist);
        journal.RecordExposure(owner, attempt.Id, receipt);
        journal.RecordMarked(owner, attempt.Id);
        Assert.Equal(attempt.ReservedBytes, journal.RecordExposureCommitted(owner, attempt.Id).ReservedBytes);
        Assert.True(journal.Complete(owner, attempt.Id, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ReceiptEncodingIsReusedOnlyForTheSameDetachedActualSelection(bool membershipChanged)
    {
        var at = new DateTime(2026, 12, 4, 0, 0, 0, DateTimeKind.Utc);
        var owner = Guid.NewGuid();
        var journal = new PlaylistCreationJournal(_recoveryDirectory);
        var attempt = journal.Begin(owner, new HashSet<Guid>(), requireExposure: true);
        var pool = Enumerable.Range(0, 21).Select(index => CreateRichPredictionItem(index, at)).ToArray();
        var selection = new RecommendationResult { UserId = owner, GeneratedAt = at, Recommendations = new Collection<RecommendedItem>(pool.Take(20).ToList()) };
        var proposed = new PlaylistExposureHistory.Publication(attempt.Id, at, selection.Recommendations.Select(item => new PlaylistExposureHistory.Title(item.ItemId, item.TmdbId, false)).ToArray(), selection.Recommendations.Select(item => item.ItemId).ToArray(), selection);
        journal.CheckExposureSize(owner, attempt.Id, proposed);
        var admitted = journal.Get(owner)!.AdmittedPrediction;
        Assert.NotNull(admitted);
        journal.CheckExposureSize(owner, attempt.Id, proposed);
        Assert.Same(admitted, journal.Get(owner)!.AdmittedPrediction);
        if (membershipChanged)
        {
            selection.Recommendations.RemoveAt(0);
            selection.Recommendations.Add(pool[20]);
        }

        var returned = Guid.NewGuid();
        journal.RecordReturned(owner, attempt.Id, returned);
        var actual = new PlaylistExposureHistory.Publication(returned, at, selection.Recommendations.Select(item => new PlaylistExposureHistory.Title(item.ItemId, item.TmdbId, false)).ToArray(), selection.Recommendations.Select(item => item.ItemId).ToArray(), selection);
        var saved = journal.RecordExposure(owner, attempt.Id, actual).Exposure!;
        if (membershipChanged) Assert.NotSame(admitted, saved.Prediction);
        else Assert.Same(admitted, saved.Prediction);
        Assert.Same(saved.Prediction, journal.RecordMarked(owner, attempt.Id).Exposure!.Prediction);
        Assert.Same(saved.Prediction, journal.RecordExposureCommitted(owner, attempt.Id).Exposure!.Prediction);
        Assert.True(new FileInfo(Assert.Single(Directory.GetFiles(_recoveryDirectory, "*.json"))).Length <= 256 * 1024);
        var history = new PlaylistExposureHistory { Clock = new PublicationClock(at) };
        history.ReplayPublished(owner, saved);
        Assert.Equal(selection.Recommendations.Select(item => item.ItemId), history.LastPublishedSelection(owner)!.Recommendations.Select(item => item.ItemId));
        var copy = saved.Selection!;
        copy.Recommendations[0].Name = "caller mutation";
        Assert.NotEqual("caller mutation", saved.Selection!.Recommendations[0].Name);
        Assert.True(journal.Complete(owner, attempt.Id, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OversizedPredictionRewritesCannotDiscardTheReturnedPlaylistOrSpendItsReservedJournalSpace(bool oversizedInputs)
    {
        var journal = new PlaylistCreationJournal(_recoveryDirectory);
        var owner = Guid.NewGuid();
        var attempt = journal.Begin(owner, new HashSet<Guid>(), requireExposure: true);
        var returned = Guid.NewGuid();
        journal.RecordReturned(owner, attempt.Id, returned);
        var path = Assert.Single(Directory.GetFiles(_recoveryDirectory, "*.json"));
        var original = File.ReadAllText(path);
        var item = new RecommendedItem
        {
            ItemId = Guid.NewGuid(), ItemType = "Movie", Name = oversizedInputs ? new string('x', 300 * 1024) : "bounded name",
            TitleMetadata = new TitleMetadataSnapshot { TmdbId = 77, FetchedAtUtc = DateTime.UtcNow.AddDays(-1), Overview = oversizedInputs ? "small metadata" : Convert.ToBase64String(System.Security.Cryptography.RandomNumberGenerator.GetBytes(400 * 1024)) }
        };
        var selection = new RecommendationResult { UserId = owner, Recommendations = [item] };
        var receipt = new PlaylistExposureHistory.Publication(returned, selection.GeneratedAt, [new(item.ItemId, 77, false)], [item.ItemId], selection);
        var maximum = attempt with { ReturnedId = returned, ExposureRequired = true, Exposure = receipt };
        var principal = System.Text.Encoding.UTF8.GetByteCount(System.Text.Json.JsonSerializer.Serialize(maximum, PlaylistPredictionCodec.JournalSizingOptions));
        var physical = System.Text.Encoding.UTF8.GetByteCount(System.Text.Json.JsonSerializer.Serialize(maximum, PlaylistPredictionCodec.JournalOptions));
        Assert.Equal(oversizedInputs, principal > 256 * 1024);
        Assert.Equal(!oversizedInputs, physical > 256 * 1024);
        Assert.Throws<IOException>(() => journal.RecordExposure(owner, attempt.Id, receipt));
        Assert.Equal(original, File.ReadAllText(path));
        var retained = journal.Get(owner)!;
        Assert.Equal(returned, retained.ReturnedId);
        Assert.Null(retained.Exposure);
        Assert.Equal(attempt.ReservedBytes, retained.ReservedBytes);
    }

    [Fact]
    public void ACompactRestoredReceiptCannotHideOversizedPredictionInputsFromAdmission()
    {
        var owner = Guid.NewGuid();
        var returned = Guid.NewGuid();
        var selection = new RecommendationResult
        {
            UserId = owner, Recommendations = [new()
            {
                ItemId = Guid.NewGuid(), Name = new string('x', 300 * 1024),
                TitleMetadata = new() { TmdbId = 77, Source = "seerr", FetchedAtUtc = DateTime.UtcNow.AddDays(-1) }
            }]
        };
        var item = selection.Recommendations[0];
        var attempt = new PlaylistCreationJournal.Attempt(Guid.NewGuid(), owner, ImmutableArray<Guid>.Empty, returned)
        {
            ExposureRequired = true, Exposure = new(returned, selection.GeneratedAt, [new(item.ItemId, 77, false)], [item.ItemId], selection)
        };
        var original = System.Text.Json.JsonSerializer.Serialize(attempt, PlaylistPredictionCodec.JournalOptions);
        Assert.True(System.Text.Encoding.UTF8.GetByteCount(original) < 256 * 1024);
        Directory.CreateDirectory(_recoveryDirectory);
        var path = Path.Join(_recoveryDirectory, owner.ToString("N") + ".json");
        File.WriteAllText(path, original);
        Assert.Throws<IOException>(() => new PlaylistCreationJournal(_recoveryDirectory));
        Assert.Equal(original, File.ReadAllText(path));
    }

    [Fact]
    public async Task ACorruptExposureOwnerDoesNotBlockOtherOwnersPlaylistPublication()
    {
        var first = CreateResult(Guid.NewGuid(), "first", 1);
        var second = CreateResult(Guid.NewGuid(), "second", 1);
        SetupEnabledUsers([first, second]);
        SetupPlaylistQuery();
        var movies = new[] { first, second }.SelectMany(result => result.Recommendations).ToDictionary(item => item.ItemId, item => (BaseItem)new Movie { Id = item.ItemId, Path = "/media/" + item.ItemId + ".mkv" });
        foreach (var movie in movies.Values) _libraryManagerMock.Setup(library => library.GetItemById(movie.Id)).Returns(movie);
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).ReturnsAsync(() => new PlaylistCreationResult(Guid.NewGuid().ToString()));
        var files = new System.IO.Abstractions.TestingHelpers.MockFileSystem();
        var directory = Path.Join(_recoveryDirectory, "exposures");
        files.Directory.CreateDirectory(directory);
        files.File.WriteAllText(Path.Join(directory, first.UserId.ToString("N") + ".json"), "{");
        var history = new PlaylistExposureHistory(directory, files, files.File.WriteAllText);
        var sync = await CreateSut(libraryServices: new PlaylistLibraryServices(null, null) { ExposureHistory = history }).UpdatePlaylistsForAllUsersAsync([first, second], TestContext.Current.CancellationToken);
        Assert.True(sync.PlaylistsFailed == 1, string.Join("\n", _pluginLogMock.Invocations.Select(invocation => string.Join(" ", invocation.Arguments))));
        Assert.Equal(1, sync.PlaylistsCreated);
        _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.Is<PlaylistCreationRequest>(request => request.UserId == first.UserId)), Times.Never);
        _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.Is<PlaylistCreationRequest>(request => request.UserId == second.UserId)), Times.Once);
    }

    [Fact]
    public async Task ExposurePruningPropagatesCancellationFromTheLiveOwnerLookup()
    {
        var owner = Guid.NewGuid();
        var history = new PlaylistExposureHistory();
        history.RecordPublished(owner, Guid.NewGuid(), [new(Guid.NewGuid(), 0, false)]);
        _userManagerMock.Setup(manager => manager.GetUsers()).Returns([]);
        _userManagerMock.Setup(manager => manager.GetUserById(owner)).Throws(new OperationCanceledException());
        SetupPlaylistQuery();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateSut(libraryServices: new PlaylistLibraryServices(null, null) { ExposureHistory = history })
            .UpdatePlaylistsForAllUsersAsync([], TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task AMarkedLegacyAttemptRecoversOnlyItsOriginalProofWithoutBorrowingCurrentPredictionsOrCreatingAgain()
    {
        var owner = new User("viewer", "test", "test");
        var at = new DateTime(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var movie = new Movie { Id = Guid.NewGuid(), Path = "/media/original-proof.mkv", ProviderIds = new() { ["Tmdb"] = "77" } };
        var inventory = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent };
        ArrangeOwnedInventory(owner, inventory, hostPopulatesEntries: false);
        var journal = new PlaylistCreationJournal(_recoveryDirectory);
        var attempt = journal.Begin(owner.Id, new HashSet<Guid> { incumbent.Id }, requireExposure: true);
        var replacement = new MediaBrowser.Controller.Playlists.Playlist
        {
            Id = Guid.NewGuid(), OwnerUserId = owner.Id, DateCreated = at, Name = incumbent.Name, LinkedChildren = [LinkedChild.Create(movie)],
            ProviderIds = new() { [RecommendationPlaylistService.ManagedOwnerProviderKey] = owner.Id.ToString("N"), [RecommendationPlaylistService.CreationAttemptProviderKey] = attempt.Id.ToString("N") }
        };
        replacement.ProviderIds[PlaylistPublicationProof.ProviderKey] = PlaylistPublicationProof.Capture(owner.Id, attempt.Id, new(replacement.Id, at, [new(movie.Id, 77, false)], [movie.Id]));
        inventory.Add(replacement.Id, replacement);
        journal.RecordReturned(owner.Id, attempt.Id, replacement.Id);
        journal.RecordMarked(owner.Id, attempt.Id);
        _libraryManagerMock.Setup(library => library.GetItemById(movie.Id)).Returns(movie);
        var history = new PlaylistExposureHistory { Clock = new PublicationClock(at.AddDays(7)) };
        var input = CreateResult(owner.Id, owner.Username, 1);
        var sync = await CreateSut(libraryServices: new PlaylistLibraryServices(null, null) { ExposureHistory = history }).UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken).ConfigureAwait(true);
        Assert.Equal(0, sync.PlaylistsFailed);
        Assert.Equal(1, sync.PlaylistsCreated);
        Assert.Equal(1, sync.TotalItemsAdded);
        Assert.DoesNotContain(incumbent.Id, inventory.Keys);
        Assert.Contains(replacement.Id, inventory.Keys);
        Assert.Equal(.175, history.CapturePenalties(owner.Id, [new(movie.Id, 77, false)])[movie.Id], precision: 12);
        Assert.Null(history.LastPublishedSelection(owner.Id));
        Assert.Null(new PlaylistCreationJournal(_recoveryDirectory).Get(owner.Id));
        _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()), Times.Never);
    }

    [Fact]
    public async Task ReceiptAdmissionCannotOvertakeAnInProgressDurableWriteForTheSameOwner()
    {
        using var started = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var armed = false;
        var journal = new PlaylistCreationJournal(_recoveryDirectory, write: (path, text) =>
        {
            if (armed)
            {
                started.Set();
                Assert.True(release.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            }

            Jellyfin.Plugin.JellyfinHelper.Services.Common.AtomicFile.WriteAllText(path, text);
        });
        var owner = Guid.NewGuid();
        var attempt = journal.Begin(owner, new HashSet<Guid>(), requireExposure: true);
        var returned = Guid.NewGuid();
        journal.RecordReturned(owner, attempt.Id, returned);
        var item = Guid.NewGuid();
        var receipt = new PlaylistExposureHistory.Publication(returned, DateTime.UtcNow, [new(item, 0, false)], [item]);
        armed = true;
        var writing = Task.Run(() => journal.RecordMarked(owner, attempt.Id), TestContext.Current.CancellationToken);
        try
        {
            Assert.True(started.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            Assert.Throws<IOException>(() => journal.CheckExposureSize(owner, attempt.Id, receipt));
            Assert.Null(journal.Get(owner)!.AdmittedPrediction);
        }
        finally
        {
            release.Set();
            await writing.ConfigureAwait(true);
        }

        Assert.Equal(attempt.Id, journal.Get(owner)!.Id);
        Assert.True(journal.Get(owner)!.Marked);
    }

    private static BaseItem[] MovieAndPlaylistCatalog(InternalItemsQuery query, IEnumerable<Movie> movies, IReadOnlyDictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> inventory)
    {
        if (query.IncludeItemTypes.Contains(BaseItemKind.Movie)) return movies.Cast<BaseItem>().ToArray();
        return query.IncludeItemTypes.Contains(BaseItemKind.Playlist) ? inventory.Values.Cast<BaseItem>().ToArray() : [];
    }

    private static bool IsPreCreateJournalWrite(string path, string text)
        => path.EndsWith(".json", StringComparison.Ordinal) && System.Text.Json.Nodes.JsonNode.Parse(text)!["returnedId"] is null;

    private sealed class DeliveryAccessChange(string phase, string boundary, string fallbackBoundary, Movie first, Movie rotated, Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> inventory)
    {
        private bool _lost;

        private static void Restrict(Movie movie, string reason)
        {
            if (reason == "virtual") movie.IsVirtualItem = true;
            if (reason == "parental") movie.InheritedParentalRatingValue = 16;
            if (reason == "excluded") movie.Path = "/restricted/item.mkv";
        }

        private void LoseAccess()
        {
            _lost = true;
            Restrict(rotated, boundary);
            Restrict(first, fallbackBoundary);
        }

        private string BoundaryFor(BaseItem item) => item.Id == rotated.Id ? boundary : fallbackBoundary;

        internal Movie? ReadMovie(Movie movie) => _lost && movie.Id == rotated.Id && boundary == "missing" ? null : movie;
        internal Movie PhysicalMovie(Guid id) => id == first.Id ? first : rotated;
        internal bool WasPlayed(BaseItem item) => _lost && BoundaryFor(item) == "played";

        internal Guid[] ReadIds()
        {
            if (phase == "resolve") LoseAccess();
            return new[] { first, rotated }.Where(movie => !_lost || BoundaryFor(movie) != "denied").Select(movie => movie.Id).ToArray();
        }

        internal BaseItem[] ReadItems(InternalItemsQuery query)
        {
            if (phase == "inventory" && query.IncludeItemTypes.Contains(BaseItemKind.Playlist) && query.User is null) LoseAccess();
            return query.IncludeItemTypes.Contains(BaseItemKind.Playlist) ? inventory.Values.Cast<BaseItem>().ToArray() : [];
        }

        internal void JournalWritten(string path, string text)
        {
            if (phase == "journal" && IsPreCreateJournalWrite(path, text)) LoseAccess();
        }
    }

    private sealed class LaterCleanupFailure(string failure, Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> inventory, Guid first, Movie movie)
    {
        internal MediaBrowser.Controller.Playlists.Playlist? Replacement { get; set; }

        internal BaseItem? ReadItem(Guid id)
        {
            if (!inventory.ContainsKey(first) && failure == "lookup" && Replacement?.Id == id) throw new IOException("later identity read failed");
            return id == movie.Id ? movie : inventory.GetValueOrDefault(id);
        }

        internal Guid[] ReadLinks(Guid id)
        {
            if (!inventory.ContainsKey(first))
            {
                if (failure == "membership") throw new IOException("later membership read failed");
                if (failure == "blocked") return [];
                if (failure == "cancel") throw new OperationCanceledException();
            }

            return inventory[id].LinkedChildren.Select(child => child.ItemId!.Value).ToArray();
        }
    }

    private sealed class ReplayCleanupScenario(string phase, string edit, Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> inventory, Guid incumbent)
    {
        internal MediaBrowser.Controller.Playlists.Playlist? Replacement { get; set; }
        internal bool Armed { get; set; }
        private bool _readFails;

        private void Change()
        {
            if (!Armed || Replacement is null) return;
            switch (edit)
            {
                case "empty": Replacement.LinkedChildren = []; break;
                case "shorter": Replacement.LinkedChildren = Replacement.LinkedChildren.Take(1).ToArray(); break;
                case "identity": Replacement.OwnerUserId = Guid.NewGuid(); break;
                case "read-failure": _readFails = true; break;
            }
        }

        internal Guid[] ReadLinks(Guid id)
            => _readFails ? throw new IOException("membership unavailable after journal completion") : inventory[id].LinkedChildren.Select(child => child.ItemId!.Value).ToArray();

        internal BaseItem[] ReadInventory(InternalItemsQuery query)
        {
            if (phase == "inventory" && query.User is not null && query.IncludeItemTypes.Contains(BaseItemKind.Playlist)) Change();
            return inventory.Values.Cast<BaseItem>().ToArray();
        }

        internal void DeleteIncumbent()
        {
            if (phase == "fallback") { Change(); throw new IOException("incumbent file location unavailable"); }
            inventory.Remove(incumbent);
        }

        internal void AfterJournalDelete(string path)
        {
            File.Delete(path);
            if (phase == "journal" && path.EndsWith(".json", StringComparison.Ordinal)) Change();
        }
    }

    private sealed class ReplacementReadScenario(Guid owner, Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> inventory, Movie movie, string change)
    {
        private bool _failLookup;
        private bool _changeOnLookup;
        private int _cleanupReads;
        internal MediaBrowser.Controller.Playlists.Playlist? Replacement { get; set; }
        internal bool Armed { get; set; }

        internal BaseItem? ReadItem(Guid id)
        {
            if (_failLookup && Replacement?.Id == id) throw new IOException("current identity lookup unavailable");
            if (_changeOnLookup && inventory.TryGetValue(id, out var held))
            {
                if (change == "lookup-cancel") throw new OperationCanceledException();
                if (change == "lookup-membership") held.LinkedChildren = [];
                if (change == "lookup-owner") held.OwnerUserId = Guid.NewGuid();
            }

            return id == movie.Id ? movie : inventory.GetValueOrDefault(id);
        }

        internal Guid[] ReadLinks(Guid id)
        {
            var observed = inventory[id];
            var ids = observed.LinkedChildren.Select(child => child.ItemId!.Value).ToArray();
            if (Armed && Replacement?.Id == id && ++_cleanupReads == 2) ChangeObservedIdentity(id, observed);
            return ids;
        }

        private void ChangeObservedIdentity(Guid id, MediaBrowser.Controller.Playlists.Playlist observed)
        {
            if (change == "missing") inventory.Remove(id);
            if (change == "lookup-failure") _failLookup = true;
            if (change == "held-id") observed.Id = Guid.NewGuid();
            if (change is "lookup-membership" or "lookup-owner" or "lookup-cancel") _changeOnLookup = true;
            if (change is "foreign-owner" or "copied-markers")
            {
                inventory[id] = new MediaBrowser.Controller.Playlists.Playlist
                {
                    Id = id, OwnerUserId = change == "foreign-owner" ? Guid.NewGuid() : owner,
                    ProviderIds = new Dictionary<string, string>(observed.ProviderIds), LinkedChildren = observed.LinkedChildren
                };
            }
        }
    }

    private sealed class PublicationClock(DateTime now) : TimeProvider
    {
        internal DateTime Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => new(Now);
    }

    [Fact]
    public async Task AmbiguityResolutionRequiresAnOwnerAndLegacyProvidersRemainConservative()
    {
        var service = CreateSut();
        await Assert.ThrowsAsync<ArgumentException>(() => service.ResolveDeferredCreationAsync(Guid.Empty, TestContext.Current.CancellationToken));
        Assert.False(await service.ResolveDeferredCreationAsync(Guid.NewGuid(), TestContext.Current.CancellationToken));
        IRecommendationPlaylistService legacy = new LegacyPlaylistProvider();
        Assert.False(await legacy.ResolveDeferredCreationAsync(Guid.NewGuid(), TestContext.Current.CancellationToken));
        _playlistManagerMock.VerifyNoOtherCalls();
        _libraryManagerMock.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AFullPlaylistJournalCannotSpendSpaceFromAnUncommittedOrFailedShrinkingRewrite(bool fails)
    {
        Directory.CreateDirectory(_recoveryDirectory);
        var firstOwner = Guid.NewGuid();
        var attempts = Enumerable.Range(0, 256).Select(index => new PlaylistCreationJournal.Attempt(Guid.NewGuid(), index == 0 ? firstOwner : Guid.NewGuid(), System.Collections.Immutable.ImmutableArray<Guid>.Empty, Guid.NewGuid())).ToArray();
        foreach (var attempt in attempts)
        {
            var json = System.Text.Json.JsonSerializer.Serialize(attempt, Jellyfin.Plugin.JellyfinHelper.Services.JsonDefaults.Options);
            var path = Path.Join(_recoveryDirectory, attempt.Owner.ToString("N") + ".json");
            File.WriteAllText(path, json + new string(' ', 256 * 1024 - 32 - System.Text.Encoding.UTF8.GetByteCount(json)), new System.Text.UTF8Encoding(false));
            Assert.Equal(256 * 1024 - 32, new FileInfo(path).Length);
        }

        PlaylistCreationJournal? journal = null;
        journal = new PlaylistCreationJournal(_recoveryDirectory, (path, contents) =>
        {
            Assert.Throws<IOException>(() => journal!.Begin(Guid.NewGuid(), new HashSet<Guid>()));
            if (fails) throw new IOException("shrinking rewrite failed");
            Jellyfin.Plugin.JellyfinHelper.Services.Common.AtomicFile.WriteAllText(path, contents);
        });
        Assert.Equal(256, journal.Pending().Length);
        Assert.Throws<IOException>(() => journal.Begin(Guid.NewGuid(), new HashSet<Guid>()));
        if (fails)
        {
            Assert.Throws<IOException>(() => journal.RecordMarked(firstOwner, attempts[0].Id));
            Assert.False(journal.Get(firstOwner)!.Marked);
            Assert.Throws<IOException>(() => journal.Begin(Guid.NewGuid(), new HashSet<Guid>()));
            Assert.Equal(64L * 1024 * 1024 - 256 * 32, Directory.GetFiles(_recoveryDirectory, "*.json").Sum(path => new FileInfo(path).Length));
        }
        else
        {
            Assert.True(journal.RecordMarked(firstOwner, attempts[0].Id).Marked);
            // Reconstruct at the real disk boundary: only the committed shrink
            // may release capacity for another owner's new durable attempt.
            var restored = new PlaylistCreationJournal(_recoveryDirectory);
            Assert.NotNull(restored.Begin(Guid.NewGuid(), new HashSet<Guid>()));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APlaylistInventoryDisappearanceCannotDiscardOrOverwriteTheOriginalAttempt(bool missingFile)
    {
        var owner = Guid.NewGuid();
        var incumbent = Guid.NewGuid();
        var returned = Guid.NewGuid();
        var original = new PlaylistCreationJournal(_recoveryDirectory);
        var attempt = original.Begin(owner, new HashSet<Guid> { incumbent });
        original.RecordReturned(owner, attempt.Id, returned);
        var path = Assert.Single(Directory.GetFiles(_recoveryDirectory, "*.json"));
        var contents = File.ReadAllText(path);
        var parked = _recoveryDirectory + "-parked";
        try
        {
            Assert.ThrowsAny<IOException>(() => new PlaylistCreationJournal(_recoveryDirectory, enumerate: directory =>
            {
                if (missingFile) throw new FileNotFoundException("inventory unavailable after the directory was observed");
                Directory.Move(directory, parked);
                return Directory.EnumerateFiles(directory, "*.json");
            }));
        }
        finally
        {
            if (Directory.Exists(parked)) Directory.Move(parked, _recoveryDirectory);
        }

        Assert.Equal(contents, File.ReadAllText(path));
        var restored = new PlaylistCreationJournal(_recoveryDirectory);
        var pending = Assert.Single(restored.Pending());
        Assert.Equal(attempt.Id, pending.Id);
        Assert.Equal(returned, pending.ReturnedId);
        Assert.Equal(incumbent, Assert.Single(pending.BeforeIds));
        Assert.Throws<IOException>(() => restored.Begin(owner, new HashSet<Guid>()));
        Assert.Equal(contents, File.ReadAllText(path));
    }

    [Fact]
    public async Task AColdPlaylistStoreRetriesRestoredInventoryOnTheSameInstanceWithoutOverwritingItsAttempt()
    {
        var owner = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var partial = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = "unproven returned identity" };
        var inventory = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent, [partial.Id] = partial };
        ArrangeOwnedInventory(owner, inventory);
        var original = new PlaylistCreationJournal(_recoveryDirectory);
        var attempt = original.Begin(owner.Id, new HashSet<Guid> { incumbent.Id });
        original.RecordReturned(owner.Id, attempt.Id, partial.Id);
        var path = Assert.Single(Directory.GetFiles(_recoveryDirectory, "*.json"));
        var contents = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
        var service = CreateSut();
        var result = CreateResult(owner.Id, owner.Username, 1);
        var parked = _recoveryDirectory + "-parked";
        Directory.Move(_recoveryDirectory, parked);
        try
        {
            await File.WriteAllTextAsync(_recoveryDirectory, "temporarily unavailable inventory", TestContext.Current.CancellationToken);
            await Assert.ThrowsAsync<IOException>(() => service.UpdatePlaylistsForAllUsersAsync([result], TestContext.Current.CancellationToken));
            Assert.Null(typeof(RecommendationPlaylistService).GetField("_creationJournal", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(service));
        }
        finally
        {
            if (File.Exists(_recoveryDirectory)) File.Delete(_recoveryDirectory);
            Directory.Move(parked, _recoveryDirectory);
        }

        Assert.Equal(1, (await service.UpdatePlaylistsForAllUsersAsync([result], TestContext.Current.CancellationToken)).PlaylistsFailed);
        var restored = Assert.IsType<PlaylistCreationJournal>(typeof(RecommendationPlaylistService).GetField("_creationJournal", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(service));
        Assert.Equal(attempt.Id, restored.Get(owner.Id)!.Id);
        Assert.Equal(contents, await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));
        Assert.Equal(2, inventory.Count);
        _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()), Times.Never);
        _libraryManagerMock.Verify(manager => manager.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()), Times.Never);
    }

    [Fact]
    public void APlaylistJournalCanBeEmptyOnFirstStartWithoutEnumeratingAnAbsentDirectory()
    {
        var enumerations = 0;
        var journal = new PlaylistCreationJournal(_recoveryDirectory, enumerate: _ =>
        {
            enumerations++;
            throw new IOException("an absent directory must not be enumerated");
        });
        Assert.Empty(journal.Pending());
        Assert.Equal(0, enumerations);
        Assert.False(Directory.Exists(_recoveryDirectory));
    }

    [Fact]
    public async Task ColdAbsentPlaylistJournalDefersRestoredReturnedUnmarkedAttempt()
    {
        var owner = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var partial = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = "unproven returned identity" };
        var inventory = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent, [partial.Id] = partial };
        ArrangeOwnedInventory(owner, inventory);
        var original = new PlaylistCreationJournal(_recoveryDirectory);
        var attempt = original.Begin(owner.Id, new HashSet<Guid> { incumbent.Id });
        original.RecordReturned(owner.Id, attempt.Id, partial.Id);
        var path = Assert.Single(Directory.GetFiles(_recoveryDirectory, "*.json"));
        var contents = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
        var parked = _recoveryDirectory + "-parked";
        Directory.Move(_recoveryDirectory, parked);
        var service = CreateSut();
        try
        {
            typeof(RecommendationPlaylistService).GetMethod("EnsureCreationRecovery", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(service, null);
        }
        finally
        {
            Directory.Move(parked, _recoveryDirectory);
        }

        Assert.Equal(1, (await service.UpdatePlaylistsForAllUsersAsync([CreateResult(owner.Id, owner.Username, 1)], TestContext.Current.CancellationToken)).PlaylistsFailed);
        Assert.Equal(contents, await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));
        Assert.Equal(attempt.Id, new PlaylistCreationJournal(_recoveryDirectory).Get(owner.Id)!.Id);
        Assert.Equal(2, inventory.Count);
        _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()), Times.Never);
        _libraryManagerMock.Verify(manager => manager.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()), Times.Never);
    }

    [Fact]
    public void ColdAbsentPlaylistJournalCannotOverwriteRestoredAttemptOnBegin()
    {
        var owner = Guid.NewGuid();
        var original = new PlaylistCreationJournal(_recoveryDirectory);
        var attempt = original.Begin(owner, new HashSet<Guid> { Guid.NewGuid() });
        original.RecordReturned(owner, attempt.Id, Guid.NewGuid());
        var path = Assert.Single(Directory.GetFiles(_recoveryDirectory, "*.json"));
        var contents = File.ReadAllText(path);
        var parked = _recoveryDirectory + "-parked";
        Directory.Move(_recoveryDirectory, parked);
        PlaylistCreationJournal cold;
        try
        {
            cold = new PlaylistCreationJournal(_recoveryDirectory);
        }
        finally
        {
            Directory.Move(parked, _recoveryDirectory);
        }

        Assert.Throws<IOException>(() => cold.Begin(owner, new HashSet<Guid>()));
        Assert.Equal(contents, File.ReadAllText(path));
        Assert.Equal(attempt.Id, cold.Get(owner)!.Id);
        var restored = Assert.IsType<PlaylistCreationJournal.Attempt[]>(cold.RefreshInitialAbsence(), exactMatch: false);
        Assert.Equal(attempt.Id, Assert.Single(restored).Id);
        cold.AcknowledgeRestoredInventory(restored);
        Assert.Null(cold.RefreshInitialAbsence());
        Assert.Equal(contents, File.ReadAllText(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FailedFirstWriteStillReloadsTheRestoredAttemptOnTheSameJournal(bool leavesEmptyDirectory)
    {
        var owner = Guid.NewGuid();
        var original = new PlaylistCreationJournal(_recoveryDirectory);
        var attempt = original.Begin(owner, new HashSet<Guid> { Guid.NewGuid() });
        var path = Assert.Single(Directory.GetFiles(_recoveryDirectory, "*.json"));
        var contents = File.ReadAllText(path);
        var parked = _recoveryDirectory + "-parked";
        Directory.Move(_recoveryDirectory, parked);
        var writes = 0;
        PlaylistCreationJournal? cold = null;
        cold = new PlaylistCreationJournal(_recoveryDirectory, write: (target, text) =>
        {
            if (++writes == 1)
            {
                Assert.Throws<IOException>(() => cold!.Begin(Guid.NewGuid(), new HashSet<Guid>()));
                if (leavesEmptyDirectory) Directory.CreateDirectory(_recoveryDirectory);
                throw new IOException("first durable write failed");
            }
            Jellyfin.Plugin.JellyfinHelper.Services.Common.AtomicFile.WriteAllText(target, text);
        });
        try
        {
            Assert.Throws<IOException>(() => cold.Begin(owner, new HashSet<Guid>()));
            Assert.Empty(cold.Pending());
            Assert.Null(cold.RefreshInitialAbsence());
            Assert.Empty(cold.Pending());
        }
        finally
        {
            if (leavesEmptyDirectory) Directory.Delete(_recoveryDirectory);
            Directory.Move(parked, _recoveryDirectory);
        }

        Assert.Throws<IOException>(() => cold.Begin(owner, new HashSet<Guid>()));
        Assert.Equal(1, writes);
        Assert.Equal(attempt.Id, cold.Get(owner)!.Id);
        Assert.Equal(contents, File.ReadAllText(path));
        var other = cold.Begin(Guid.NewGuid(), new HashSet<Guid>());
        Assert.Equal(other.Id, cold.Get(other.Owner)!.Id);
    }

    [Fact]
    public void AnEmptyDirectoryRefreshStillAllowsTheNormalFirstCreation()
    {
        var journal = new PlaylistCreationJournal(_recoveryDirectory);
        Directory.CreateDirectory(_recoveryDirectory);
        Assert.Null(journal.RefreshInitialAbsence());
        var owner = Guid.NewGuid();
        var attempt = journal.Begin(owner, new HashSet<Guid>());
        Assert.Equal(attempt.Id, new PlaylistCreationJournal(_recoveryDirectory).Get(owner)!.Id);
        Assert.Null(journal.RefreshInitialAbsence());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RestoredGuardAfterPrecreateSnapshotStillProtectsManualPlaylist(bool removeAll)
    {
        var owner = new User("viewer", "test", "test");
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var manual = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = incumbent.Name };
        var items = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent, [manual.Id] = manual };
        ArrangeOwnedInventory(owner, items);
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns((PlaylistCreationRequest request) =>
        {
            var replacement = new MediaBrowser.Controller.Playlists.Playlist
            {
                Id = Guid.NewGuid(), OwnerUserId = request.UserId, Name = request.Name,
                LinkedChildren = request.ItemIdList.Select(id => LinkedChild.Create(new Movie { Id = id })).ToArray()
            };
            items[replacement.Id] = replacement;
            return Task.FromResult(new PlaylistCreationResult(replacement.Id.ToString()));
        });
        var original = new PlaylistCreationJournal(_recoveryDirectory);
        var attempt = original.Begin(owner.Id, new HashSet<Guid> { incumbent.Id });
        Assert.True(original.Complete(owner.Id, attempt.Id, cancellationToken: TestContext.Current.CancellationToken));
        var parked = _recoveryDirectory + "-parked";
        Directory.Move(_recoveryDirectory, parked);
        var service = CreateSut();
        var reads = 0;
        _userManagerMock.Setup(manager => manager.GetUserById(owner.Id)).Returns(() =>
        {
            if (++reads == 3) Directory.Move(parked, _recoveryDirectory);
            return owner;
        });
        try
        {
            var result = await service.UpdatePlaylistsForAllUsersAsync([CreateResult(owner.Id, owner.Username, 1)], TestContext.Current.CancellationToken);
            Assert.Equal(1, result.PlaylistsCreated);
            Assert.Equal(1, result.OldPlaylistsRemoved);
            Assert.True(items.ContainsKey(manual.Id));
            Assert.Empty(manual.ProviderIds);
            if (removeAll)
            {
                Assert.Equal(2, await service.RemoveAllRecommendationPlaylistsAsync(TestContext.Current.CancellationToken));
                Assert.Empty(items);
            }
        }
        finally
        {
            if (Directory.Exists(parked)) Directory.Move(parked, _recoveryDirectory);
        }
    }

    [Fact]
    public void ColdAbsentPlaylistJournalReloadsRestoredOwnerGuardBeforeAdmission()
    {
        var owner = Guid.NewGuid();
        var incumbent = Guid.NewGuid();
        var original = new PlaylistCreationJournal(_recoveryDirectory);
        var attempt = original.Begin(owner, new HashSet<Guid> { incumbent });
        Assert.True(original.Complete(owner, attempt.Id, cancellationToken: TestContext.Current.CancellationToken));
        var guard = Assert.Single(Directory.GetFiles(_recoveryDirectory, "*.guard"));
        var contents = File.ReadAllText(guard);
        var parked = _recoveryDirectory + "-parked";
        Directory.Move(_recoveryDirectory, parked);
        PlaylistCreationJournal cold;
        try
        {
            cold = new PlaylistCreationJournal(_recoveryDirectory);
        }
        finally
        {
            Directory.Move(parked, _recoveryDirectory);
        }

        var foreign = Guid.NewGuid();
        cold.Begin(owner, new HashSet<Guid> { incumbent, foreign });
        Assert.True(cold.AllowsLegacyDeletion(owner, incumbent));
        Assert.False(cold.AllowsLegacyDeletion(owner, foreign));
        Assert.Equal(contents, File.ReadAllText(guard));
    }

    [Fact]
    public void ColdAbsentPlaylistJournalPreservesMalformedReturnedEnvelope()
    {
        var owner = Guid.NewGuid();
        var cold = new PlaylistCreationJournal(_recoveryDirectory);
        Directory.CreateDirectory(_recoveryDirectory);
        var path = Path.Join(_recoveryDirectory, owner.ToString("N") + ".json");
        File.WriteAllText(path, "{");
        Assert.Throws<IOException>(() => cold.Begin(owner, new HashSet<Guid>()));
        Assert.Equal("{", File.ReadAllText(path));
    }

    [Theory]
    [InlineData("sync", true)]
    [InlineData("disabled", true)]
    [InlineData("remove-all", true)]
    [InlineData("rollback", true)]
    [InlineData("sync", false)]
    [InlineData("disabled", false)]
    [InlineData("remove-all", false)]
    [InlineData("rollback", false)]
    public async Task OrdinaryLifecycleCleanupPreservesMixedPlaylistLocations(string phase, bool nativeResolvable)
    {
        var owner = new User("viewer", "test", "test");
        var root = Path.Join(_recoveryDirectory, "native");
        var folder = nativeResolvable ? Path.Join(root, "owned") : Path.Join(root, "nested", "owned");
        Directory.CreateDirectory(folder);
        var sentinel = Path.Join(folder, "foreign-media.mkv");
        await File.WriteAllTextAsync(sentinel, "original media sentinel", TestContext.Current.CancellationToken);
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username), Path = phase == "rollback" ? string.Empty : folder };
        incumbent.ProviderIds[RecommendationPlaylistService.ManagedOwnerProviderKey] = owner.Id.ToString("N");
        var inventory = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent };
        ArrangeOwnedInventory(owner, inventory);
        _playlistManagerMock.Setup(manager => manager.GetPlaylistsFolder(owner.Id)).Returns(new Folder { Path = root });
        MediaBrowser.Controller.Playlists.Playlist? replacement = null;
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns((PlaylistCreationRequest request) =>
        {
            replacement = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Path = phase == "rollback" ? folder : string.Empty };
            inventory.Add(replacement.Id, replacement);
            return Task.FromResult(new PlaylistCreationResult(replacement.Id.ToString()));
        });
        if (phase == "disabled") owner.SetPermission(Jellyfin.Database.Implementations.Enums.PermissionKind.IsDisabled, true);
        if (phase == "rollback") _libraryManagerMock.Setup(manager => manager.UpdateItemAsync(It.IsAny<BaseItem>(), It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("marker unavailable"));
        var service = CreateSut();
        await AssertMixedLocationLifecycleAsync(service, owner, phase, nativeResolvable);

        var target = phase == "rollback" ? Assert.IsType<MediaBrowser.Controller.Playlists.Playlist>(replacement) : incumbent;
        _libraryManagerMock.Verify(manager => manager.DeleteItem(target, It.Is<DeleteOptions>(options => options.DeleteFileLocation)), Times.Never);
        _libraryManagerMock.Verify(manager => manager.DeleteItem(target, It.Is<DeleteOptions>(options => !options.DeleteFileLocation)), nativeResolvable ? Times.Never : Times.Once);
        Assert.Equal(nativeResolvable, inventory.ContainsKey(target.Id));
        Assert.Equal("original media sentinel", await File.ReadAllTextAsync(sentinel, TestContext.Current.CancellationToken));
        if (phase == "rollback") Assert.True(inventory.ContainsKey(incumbent.Id));
    }

    private static async Task AssertMixedLocationLifecycleAsync(RecommendationPlaylistService service, User owner, string phase, bool nativeResolvable)
    {
        if (phase == "remove-all")
        {
            Assert.Equal(nativeResolvable ? 0 : 1, await service.RemoveAllRecommendationPlaylistsAsync(TestContext.Current.CancellationToken));
        }
        else
        {
            var sync = await service.UpdatePlaylistsForAllUsersAsync(phase == "disabled" ? [] : [CreateResult(owner.Id, owner.Username, 1)], TestContext.Current.CancellationToken);
            Assert.Equal(phase == "rollback" ? 1 : 0, sync.PlaylistsFailed);
            if (phase != "rollback") Assert.Equal(nativeResolvable ? 0 : 1, sync.OldPlaylistsRemoved);
        }
    }

    [Fact]
    public void MaximumPlaylistOwnerSnapshotFitsTheEnvelopeAndInvalidAttemptTransitionsCannotReplaceItsProvenance()
    {
        var journal = new PlaylistCreationJournal(_recoveryDirectory);
        var owner = Guid.NewGuid();
        var ids = Enumerable.Range(0, 4095).Select(_ => Guid.NewGuid()).ToHashSet();
        var attempt = journal.Begin(owner, ids);
        Assert.Equal(4095, attempt.BeforeIds.Length);
        Assert.InRange(new FileInfo(Assert.Single(Directory.GetFiles(_recoveryDirectory, "*.json"))).Length, 1, 256 * 1024);
        Assert.Throws<IOException>(() => journal.Begin(owner, new HashSet<Guid>()));
        Assert.Throws<IOException>(() => journal.RecordReturned(owner, attempt.Id, ids.First()));
        Assert.Throws<IOException>(() => journal.RecordMarked(owner, Guid.NewGuid()));
        Assert.False(journal.Complete(owner, Guid.NewGuid(), cancellationToken: TestContext.Current.CancellationToken));
        Assert.Equal(attempt, journal.Get(owner));
        Assert.Throws<IOException>(() => journal.Begin(Guid.NewGuid(), ids.Append(Guid.NewGuid()).ToHashSet()));
        Assert.True(journal.Complete(owner, attempt.Id, cancellationToken: TestContext.Current.CancellationToken));
        Assert.False(journal.Complete(owner, attempt.Id, cancellationToken: TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("owner", false)]
    [InlineData("marker", false)]
    [InlineData("owner", true)]
    [InlineData("marker", true)]
    public void DatabaseOnlyDeletionRejectsEligibilityChangesBeforeDirectAndFallbackCalls(string change, bool fallback)
    {
        var owner = Guid.NewGuid();
        Directory.CreateDirectory(_recoveryDirectory);
        var path = Path.Join(_recoveryDirectory, "foreign.mkv");
        File.WriteAllText(path, "retained media");
        var playlist = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner, Path = path };
        playlist.ProviderIds[RecommendationPlaylistService.ManagedOwnerProviderKey] = owner.ToString("N");
        _libraryManagerMock.Setup(manager => manager.GetItemById(playlist.Id)).Returns(playlist);
        void ChangeEligibility()
        {
            if (change == "owner") playlist.OwnerUserId = Guid.NewGuid();
            else playlist.ProviderIds[RecommendationPlaylistService.ManagedOwnerProviderKey] = Guid.NewGuid().ToString("N");
        }

        var checks = 0;
        Func<bool> canDelete = () =>
        {
            if (!fallback && ++checks == 2) ChangeEligibility();
            return true;
        };
        if (fallback)
        {
            _libraryManagerMock.Setup(manager => manager.DeleteItem(playlist, It.IsAny<DeleteOptions>())).Callback(() =>
            {
                ChangeEligibility();
                throw new IOException("first DB delete failed after an ownership change");
            });
        }

        var method = typeof(RecommendationPlaylistService).GetMethod("TryRemovePlaylistCore", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        Assert.False(Assert.IsType<bool>(method.Invoke(CreateSut(), [playlist, owner, canDelete, true])));
        _libraryManagerMock.Verify(manager => manager.DeleteItem(playlist, It.IsAny<DeleteOptions>()), fallback ? Times.Once : Times.Never);
        _libraryManagerMock.Verify(manager => manager.DeleteItem(playlist, It.Is<DeleteOptions>(options => options.DeleteFileLocation)), Times.Never);
        Assert.Equal("retained media", File.ReadAllText(path));
    }

    [Theory]
    [InlineData("native-child", true)]
    [InlineData("tagged-external", true)]
    [InlineData("xml-external", true)]
    [InlineData("nested-media-only", false)]
    [InlineData("native-root-changed", true)]
    public async Task NormalRemovalMatchesPinnedNativeDirectoryResolverWithoutMutatingUnprovedFiles(string location, bool retained)
    {
        var owner = new User("viewer", "test", "test");
        var root = Path.Join(_recoveryDirectory, "native");
        var path = location switch
        {
            "tagged-external" => Path.Join(_recoveryDirectory, "external", "manual [PLAYLIST]"),
            "xml-external" => Path.Join(_recoveryDirectory, "external", "manual"),
            "nested-media-only" => Path.Join(root, "nested", "manual"),
            _ => Path.Join(root, "manual")
        };
        Directory.CreateDirectory(path);
        await File.WriteAllTextAsync(Path.Join(path, "foreign.mkv"), "retained media", TestContext.Current.CancellationToken);
        if (location == "xml-external") await File.WriteAllTextAsync(Path.Join(path, "backup-playlist.XML"), "retained definition", TestContext.Current.CancellationToken);
        var playlist = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Path = path, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        playlist.ProviderIds[RecommendationPlaylistService.ManagedOwnerProviderKey] = owner.Id.ToString("N");
        var items = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [playlist.Id] = playlist };
        ArrangeOwnedInventory(owner, items);
        var rootReads = 0;
        _playlistManagerMock.Setup(manager => manager.GetPlaylistsFolder(owner.Id)).Returns(() => new Folder
        {
            Path = location == "native-root-changed" && ++rootReads > 1 ? Path.Join(_recoveryDirectory, "new-native") : root
        });
        var sync = await CreateSut().UpdatePlaylistsForAllUsersAsync([CreateResult(owner.Id, owner.Username, 0)], TestContext.Current.CancellationToken);
        Assert.Equal(retained ? 0 : 1, sync.OldPlaylistsRemoved);
        Assert.Equal(retained, items.ContainsKey(playlist.Id));
        _libraryManagerMock.Verify(manager => manager.DeleteItem(playlist, It.Is<DeleteOptions>(options => options.DeleteFileLocation)), Times.Never);
        _libraryManagerMock.Verify(manager => manager.DeleteItem(playlist, It.Is<DeleteOptions>(options => !options.DeleteFileLocation)), retained ? Times.Never : Times.Once);
        Assert.Equal("retained media", await File.ReadAllTextAsync(Path.Join(path, "foreign.mkv"), TestContext.Current.CancellationToken));
        if (location == "xml-external") Assert.Equal("retained definition", await File.ReadAllTextAsync(Path.Join(path, "backup-playlist.XML"), TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task LegacyNameOnlyDatabaseCleanupAllowsAnUnprovedManagedMarkerWhenTheJournalAllowsIt()
    {
        var owner = new User("legacy", "test", "test");
        var playlist = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        playlist.ProviderIds[RecommendationPlaylistService.ManagedOwnerProviderKey] = Guid.NewGuid().ToString("N");
        var items = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [playlist.Id] = playlist };
        ArrangeOwnedInventory(owner, items);
        Assert.True(new PlaylistCreationJournal(_recoveryDirectory).AllowsLegacyDeletion(owner.Id, playlist.Id));
        var sync = await CreateSut().UpdatePlaylistsForAllUsersAsync([CreateResult(owner.Id, owner.Username, 0)], TestContext.Current.CancellationToken);
        Assert.Equal(1, sync.OldPlaylistsRemoved);
        Assert.Empty(items);
        _libraryManagerMock.Verify(manager => manager.DeleteItem(playlist, It.Is<DeleteOptions>(options => !options.DeleteFileLocation)), Times.Once);
    }

    [Theory]
    [InlineData(null, ".m3u", true)]
    [InlineData(CollectionType.music, ".M3U", true)]
    [InlineData(CollectionType.movies, ".m3u", false)]
    [InlineData(null, ".mkv", false)]
    public async Task FilePlaylistRetentionUsesPinnedSupportedExtensionsAndCollectionTypes(CollectionType? collectionType, string extension, bool retained)
    {
        var owner = new User("viewer", "test", "test");
        Directory.CreateDirectory(_recoveryDirectory);
        var path = Path.Join(_recoveryDirectory, "manual" + extension);
        await File.WriteAllTextAsync(path, "retained file", TestContext.Current.CancellationToken);
        var playlist = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Path = path, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        playlist.ProviderIds[RecommendationPlaylistService.ManagedOwnerProviderKey] = owner.Id.ToString("N");
        var items = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [playlist.Id] = playlist };
        ArrangeOwnedInventory(owner, items);
        _libraryManagerMock.Setup(manager => manager.GetCollectionFolders(playlist)).Returns([new CollectionFolder { CollectionType = collectionType }]);
        var sync = await CreateSut().UpdatePlaylistsForAllUsersAsync([CreateResult(owner.Id, owner.Username, 0)], TestContext.Current.CancellationToken);
        Assert.Equal(retained ? 0 : 1, sync.OldPlaylistsRemoved);
        Assert.Equal(retained, items.ContainsKey(playlist.Id));
        _libraryManagerMock.Verify(manager => manager.DeleteItem(playlist, It.Is<DeleteOptions>(options => options.DeleteFileLocation)), Times.Never);
        _libraryManagerMock.Verify(manager => manager.DeleteItem(playlist, It.Is<DeleteOptions>(options => !options.DeleteFileLocation)), retained ? Times.Never : Times.Once);
        Assert.Equal("retained file", await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("current", 1)]
    [InlineData("owner", 0)]
    [InlineData("marker", 0)]
    [InlineData("type", 0)]
    public async Task InactiveOwnerSweepResolvesTheCurrentNativePlaylistUnderItsOwnerLease(string change, int expectedRemoved)
    {
        var owner = Guid.NewGuid();
        var root = Path.Join(_recoveryDirectory, "native");
        var path = Path.Join(root, "owned");
        Directory.CreateDirectory(path);
        var snapshot = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner, Path = "stale detached path" };
        snapshot.ProviderIds[RecommendationPlaylistService.ManagedOwnerProviderKey] = owner.ToString("N");
        var playlist = new MediaBrowser.Controller.Playlists.Playlist { Id = snapshot.Id, OwnerUserId = change == "owner" ? Guid.NewGuid() : owner, Path = path };
        playlist.ProviderIds[RecommendationPlaylistService.ManagedOwnerProviderKey] = change == "marker" ? Guid.NewGuid().ToString("N") : owner.ToString("N");
        BaseItem current = change == "type" ? new Folder { Id = snapshot.Id, Path = path } : playlist;
        _userManagerMock.Setup(manager => manager.GetUsers()).Returns(Array.Empty<User>());
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([snapshot]);
        _libraryManagerMock.Setup(manager => manager.GetItemById(snapshot.Id)).Returns(() => current);
        _playlistManagerMock.Setup(manager => manager.GetPlaylistsFolder(owner)).Returns(new Folder { Path = root });
        _libraryManagerMock.Setup(manager => manager.DeleteItem(It.Is<BaseItem>(item => ReferenceEquals(item, playlist)), It.IsAny<DeleteOptions>())).Callback<BaseItem, DeleteOptions>((item, options) =>
        {
            Assert.Same(playlist, item);
            Assert.True(options.DeleteFileLocation);
            Directory.Delete(path);
            current = null!;
        });
        var sync = await CreateSut().UpdatePlaylistsForAllUsersAsync([], TestContext.Current.CancellationToken);
        Assert.Equal(expectedRemoved, sync.OldPlaylistsRemoved);
        _libraryManagerMock.Verify(manager => manager.DeleteItem(It.Is<BaseItem>(item => ReferenceEquals(item, playlist)), It.Is<DeleteOptions>(options => options.DeleteFileLocation)), expectedRemoved == 1 ? Times.Once : Times.Never);
        _libraryManagerMock.Verify(manager => manager.DeleteItem(It.Is<BaseItem>(item => ReferenceEquals(item, snapshot)), It.IsAny<DeleteOptions>()), Times.Never);
        Assert.Equal(expectedRemoved == 0, Directory.Exists(path));
    }

    [Fact]
    public void RestoredPlaylistGuardsAndPendingAttemptsShareTheSameOwnerLimit()
    {
        Directory.CreateDirectory(_recoveryDirectory);
        var owners = Enumerable.Range(0, 4096).Select(_ => Guid.NewGuid()).ToArray();
        foreach (var owner in owners)
        {
            File.WriteAllText(Path.Join(_recoveryDirectory, owner.ToString("N") + ".guard"), owner.ToString("N"));
        }

        var attempt = new PlaylistCreationJournal.Attempt(Guid.NewGuid(), Guid.NewGuid(), System.Collections.Immutable.ImmutableArray<Guid>.Empty);
        var path = Path.Join(_recoveryDirectory, attempt.Owner.ToString("N") + ".json");
        var contents = System.Text.Json.JsonSerializer.Serialize(attempt, Jellyfin.Plugin.JellyfinHelper.Services.JsonDefaults.Options);
        File.WriteAllText(path, contents);
        Assert.Throws<IOException>(() => new PlaylistCreationJournal(_recoveryDirectory));
        Assert.Equal(contents, File.ReadAllText(path));
        Assert.Equal(4096, Directory.GetFiles(_recoveryDirectory, "*.guard").Length);
        File.Delete(path);
        var permitted = attempt with { Owner = owners[0] };
        File.WriteAllText(Path.Join(_recoveryDirectory, permitted.Owner.ToString("N") + ".json"), System.Text.Json.JsonSerializer.Serialize(permitted, Jellyfin.Plugin.JellyfinHelper.Services.JsonDefaults.Options));
        var restored = new PlaylistCreationJournal(_recoveryDirectory);
        Assert.Equal(permitted.Id, Assert.Single(restored.Pending()).Id);
        Assert.False(restored.AllowsLegacyDeletion(permitted.Owner, Guid.NewGuid()));
    }

    [Theory]
    [InlineData("owner")]
    [InlineData("duplicate")]
    [InlineData("empty")]
    [InlineData("name")]
    [InlineData("oversize")]
    [InlineData("budget")]
    public void InvalidOrUnavailableCleanupGuardsCannotGrantLegacyDeletionPermission(string invalid)
    {
        var directory = Path.Join(_recoveryDirectory, "guard-" + invalid);
        Directory.CreateDirectory(directory);
        var owner = Guid.NewGuid();
        var id = Guid.NewGuid();
        var path = Path.Join(directory, (invalid == "name" ? "invalid" : owner.ToString("N")) + ".guard");
        var contents = owner.ToString("N");
        if (invalid == "owner") contents = Guid.NewGuid().ToString("N");
        if (invalid == "duplicate") contents += "\n" + id.ToString("N") + "\n" + id.ToString("N");
        if (invalid == "empty") contents += "\n" + Guid.Empty.ToString("N");
        File.WriteAllText(path, contents, new System.Text.UTF8Encoding(false));
        if (invalid == "oversize")
        {
            using var file = File.OpenWrite(path);
            file.SetLength(256 * 1024 + 1);
        }

        Assert.Throws<IOException>(() => new PlaylistCreationJournal(directory, byteBudget: invalid == "budget" ? 31 : PlaylistCreationJournal.MaximumJournalBytes));
        Assert.True(File.Exists(path));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("malformed")]
    [InlineData("path-file")]
    [InlineData("wrong-filename")]
    [InlineData("missing-before")]
    [InlineData("duplicate-before")]
    [InlineData("marked-without-return")]
    [InlineData("oversize")]
    public void InvalidPlaylistCreationEvidenceCannotBeRestoredAsEmptyOrDeleted(string boundary)
    {
        Directory.CreateDirectory(_recoveryDirectory);
        if (boundary == "path-file")
        {
            var notDirectory = Path.Join(_recoveryDirectory, "not-a-directory");
            File.WriteAllText(notDirectory, "original evidence");
            Assert.Throws<IOException>(() => new PlaylistCreationJournal(notDirectory));
            Assert.True(File.Exists(notDirectory));
            return;
        }

        var journal = new PlaylistCreationJournal(_recoveryDirectory);
        var original = journal.Begin(Guid.NewGuid(), new HashSet<Guid>());
        var path = Assert.Single(Directory.GetFiles(_recoveryDirectory, "*.json"));
        var contents = boundary switch
        {
            "null" => "null",
            "malformed" => "{",
            "missing-before" => System.Text.Json.JsonSerializer.Serialize(new { original.Id, original.Owner }, Jellyfin.Plugin.JellyfinHelper.Services.JsonDefaults.Options),
            "duplicate-before" => System.Text.Json.JsonSerializer.Serialize(original with { BeforeIds = System.Collections.Immutable.ImmutableArray.Create(original.Owner, original.Owner) }, Jellyfin.Plugin.JellyfinHelper.Services.JsonDefaults.Options),
            "marked-without-return" => System.Text.Json.JsonSerializer.Serialize(original with { Marked = true }, Jellyfin.Plugin.JellyfinHelper.Services.JsonDefaults.Options),
            "oversize" => new string(' ', 256 * 1024 + 1),
            _ => File.ReadAllText(path)
        };
        File.WriteAllText(path, contents);
        if (boundary == "wrong-filename")
        {
            var renamed = Path.Join(_recoveryDirectory, Guid.NewGuid().ToString("N") + ".json");
            File.Move(path, renamed);
            path = renamed;
        }

        Assert.Throws<IOException>(() => new PlaylistCreationJournal(_recoveryDirectory));
        Assert.True(File.Exists(path));
        Assert.Single(Directory.GetFiles(_recoveryDirectory, "*.json"));
    }

    [Fact]
    public void InaccessiblePlaylistRecoveryDoesNotBecomeAnEmptyJournalAndItsOriginalAttemptStillRestores()
    {
        var original = new PlaylistCreationJournal(_recoveryDirectory);
        var attempt = original.Begin(Guid.NewGuid(), new HashSet<Guid>());
        Assert.Throws<IOException>(() => new PlaylistCreationJournal(_recoveryDirectory, enumerate: _ => throw new UnauthorizedAccessException("journal unavailable")));
        var restored = new PlaylistCreationJournal(_recoveryDirectory);
        Assert.Equal(attempt.Id, Assert.Single(restored.Pending()).Id);
        Assert.Single(Directory.GetFiles(_recoveryDirectory, "*.json"));
    }

    [Fact]
    public async Task APlaylistAttemptCannotBeCompletedOrRewrittenWhileItsDurableMarkIsStillBeingWritten()
    {
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var stall = false;
        var journal = new PlaylistCreationJournal(_recoveryDirectory, (path, contents) =>
        {
            if (stall)
            {
                started.TrySetResult();
                release.Wait(TestContext.Current.CancellationToken);
            }

            Jellyfin.Plugin.JellyfinHelper.Services.Common.AtomicFile.WriteAllText(path, contents);
        });
        var attempt = journal.Begin(Guid.NewGuid(), new HashSet<Guid>());
        journal.RecordReturned(attempt.Owner, attempt.Id, Guid.NewGuid());
        stall = true;
        var marking = Task.Run(() => journal.RecordMarked(attempt.Owner, attempt.Id), TestContext.Current.CancellationToken);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            Assert.Throws<IOException>(() => journal.Complete(attempt.Owner, attempt.Id, cancellationToken: TestContext.Current.CancellationToken));
            Assert.Throws<IOException>(() => journal.RecordMarked(attempt.Owner, attempt.Id));
            Assert.False(journal.Get(attempt.Owner)!.Marked);
        }
        finally
        {
            release.Set();
            await marking.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        }

        Assert.True(journal.Get(attempt.Owner)!.Marked);
        Assert.True(journal.Complete(attempt.Owner, attempt.Id, cancellationToken: TestContext.Current.CancellationToken));
        Assert.Empty(journal.Pending());
    }

    [Fact]
    public void HostOwnerPredicateHydratesOnlyTheOwnersPlaylistsIncludingHiddenOnesAndReleasesTheDatabaseContext()
    {
        var owner = Guid.NewGuid();
        var otherOwner = Guid.NewGuid();
        var hidden = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner, OpenAccess = false, Path = "/hidden/playlists/item" };
        var visible = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner };
        static string Data(Guid user) => string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{{\"OwnerUserId\":\"{user:N}\"}}");
        var playlistType = typeof(MediaBrowser.Controller.Playlists.Playlist).FullName!;
        var data = new[]
        {
            new BaseItemEntity { Id = hidden.Id, Type = playlistType, Data = Data(owner) },
            new BaseItemEntity { Id = visible.Id, Type = playlistType, Data = Data(owner) },
            new BaseItemEntity { Id = Guid.NewGuid(), Type = typeof(Movie).FullName!, OwnerId = owner, Data = Data(otherOwner) }
        }.Concat(Enumerable.Range(0, 5000).Select(_ => new BaseItemEntity { Id = Guid.NewGuid(), Type = playlistType, Data = Data(otherOwner) })).AsQueryable();
        var set = new Mock<DbSet<BaseItemEntity>>();
        set.As<IQueryable<BaseItemEntity>>().Setup(query => query.Provider).Returns(data.Provider);
        set.As<IQueryable<BaseItemEntity>>().Setup(query => query.Expression).Returns(data.Expression);
        set.As<IQueryable<BaseItemEntity>>().Setup(query => query.ElementType).Returns(data.ElementType);
        set.As<IQueryable<BaseItemEntity>>().Setup(query => query.GetEnumerator()).Returns(() => data.GetEnumerator());
        var context = new Mock<JellyfinDbContext>(new DbContextOptionsBuilder<JellyfinDbContext>().Options, Mock.Of<ILogger<JellyfinDbContext>>(), Mock.Of<IJellyfinDatabaseProvider>(), Mock.Of<IEntityFrameworkCoreLockingBehavior>());
        context.Setup(database => database.Set<BaseItemEntity>()).Returns(set.Object);
        var disposed = false;
        context.Setup(database => database.Dispose()).Callback(() => disposed = true);
        var factory = new Mock<IDbContextFactory<JellyfinDbContext>>();
        factory.Setup(database => database.CreateDbContext()).Returns(context.Object);
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) =>
        {
            Assert.True(disposed);
            Assert.Null(query.User);
            Assert.False(query.GroupByPresentationUniqueKey);
            Assert.Equal(new[] { hidden.Id, visible.Id }.Order(), query.ItemIds.Order());
            return [hidden, visible];
        });
        var inventory = new HostedPlaylistInventory(_libraryManagerMock.Object, factory.Object);
        Assert.Equal(new[] { hidden.Id, visible.Id }.Order(), inventory.LoadOwned(owner).Select(item => item.Id).Order());
        context.Verify(database => database.Dispose(), Times.Once);
        _libraryManagerMock.Verify(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>()), Times.Once);
    }

    [Fact]
    public void EmptyHostOwnerInventoryCannotTurnIntoAnUnscopedPlaylistRead()
    {
        var library = new Mock<ILibraryManager>(MockBehavior.Strict);
        var inventory = new HostedPlaylistInventory(library.Object, _ => []);
        Assert.Empty(inventory.LoadOwned(Guid.NewGuid()));
        library.VerifyNoOtherCalls();
    }

    [Fact]
    public void HostOwnerInventoryRejectsAnIncompleteHydratedSnapshot()
    {
        var inventory = new HostedPlaylistInventory(_libraryManagerMock.Object, _ => [Guid.NewGuid()]);
        Assert.Throws<IOException>(() => inventory.LoadOwned(Guid.NewGuid()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HostOwnerInventoryCannotPublishRowsWithUnresolvedTypeOrOwnership(bool playlist)
    {
        BaseItem item = playlist ? new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = Guid.Empty } : new Movie { Id = Guid.NewGuid() };
        _libraryManagerMock.Setup(library => library.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([item]);
        var inventory = new HostedPlaylistInventory(_libraryManagerMock.Object, _ => [item.Id]);
        Assert.Throws<IOException>(() => inventory.LoadOwned(Guid.NewGuid()));
    }

    [Fact]
    public void HostOwnerPredicateBoundsIdsBeforeHydratingAnyPlaylistRows()
    {
        var owner = Guid.NewGuid();
        var data = string.Create(System.Globalization.CultureInfo.InvariantCulture, $"{{\"OwnerUserId\":\"{owner:N}\"}}");
        var rows = Enumerable.Range(0, 4097).Select(_ => new BaseItemEntity { Id = Guid.NewGuid(), Type = typeof(MediaBrowser.Controller.Playlists.Playlist).FullName!, Data = data }).AsQueryable();
        Assert.Throws<IOException>(() => HostedPlaylistInventory.CaptureOwnedIds(rows, owner));
        Assert.Throws<ArgumentException>(() => HostedPlaylistInventory.CaptureOwnedIds(rows, Guid.Empty));
    }

    [Fact]
    public async Task OwnerLifecycleLeasesBoundAndDrainCancelledWaitersWithoutBlockingAnUnrelatedOwner()
    {
        var operations = new PlaylistOwnerOperations();
        var owner = Guid.NewGuid();
        using var current = await operations.EnterAsync(owner, TestContext.Current.CancellationToken);
        Assert.Null(operations.TryEnter(owner));
        using var cancelled = new CancellationTokenSource();
        var waiting = Enumerable.Range(0, 63).Select(_ => operations.EnterAsync(owner, cancelled.Token)).ToArray();
        Assert.All(waiting, task => Assert.False(task.IsCompleted));
        await Assert.ThrowsAsync<IOException>(() => operations.EnterAsync(owner, TestContext.Current.CancellationToken));
        Assert.Null(operations.TryEnter(owner));
        using var other = await operations.EnterAsync(Guid.NewGuid(), TestContext.Current.CancellationToken);
        await cancelled.CancelAsync();
        foreach (var task in waiting) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        current.Dispose();
        using var resumed = await operations.EnterAsync(owner, TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        resumed.Dispose(); other.Dispose();
        var registry = (System.Collections.IDictionary)typeof(PlaylistOwnerOperations).GetField("_entries", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(operations)!;
        Assert.Empty(registry);
    }

    [Fact]
    public async Task OwnerLifecycleRegistryRefusesA4097thOwnerAndReleasesItsCapacityAfterAllLeasesDrain()
    {
        var operations = new PlaylistOwnerOperations();
        var leases = new List<IDisposable>();
        try
        {
            foreach (var _ in Enumerable.Range(0, 4096))
            {
                leases.Add(await operations.EnterAsync(Guid.NewGuid(), TestContext.Current.CancellationToken));
            }

            await Assert.ThrowsAsync<IOException>(() => operations.EnterAsync(Guid.NewGuid(), TestContext.Current.CancellationToken));
            Assert.Null(operations.TryEnter(Guid.NewGuid()));
            Assert.Null(operations.TryEnter(Guid.NewGuid()));
        }
        finally
        {
            foreach (var lease in leases) lease.Dispose();
        }

        using var resumed = await operations.EnterAsync(Guid.NewGuid(), TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task AFullOwnerOperationQueueMakesPublicSyncPreserveTheIncumbentWithoutCallingTheHost()
    {
        var owner = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var items = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent };
        ArrangeOwnedInventory(owner, items);
        var service = CreateSut();
        var operations = OwnerOperations(service);
        using var current = await operations.EnterAsync(owner.Id, TestContext.Current.CancellationToken);
        using var cancellation = new CancellationTokenSource();
        var waiting = Enumerable.Range(0, 63).Select(_ => operations.EnterAsync(owner.Id, cancellation.Token)).ToArray();
        try
        {
            var result = await service.UpdatePlaylistsForAllUsersAsync([CreateResult(owner.Id, owner.Username, 1)], TestContext.Current.CancellationToken);
            Assert.Equal(1, result.PlaylistsFailed);
            Assert.Equal(incumbent.Id, Assert.Single(items.Values).Id);
            _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()), Times.Never);
            _libraryManagerMock.Verify(manager => manager.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()), Times.Never);
        }
        finally
        {
            await cancellation.CancelAsync();
            foreach (var task in waiting) await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task);
        }
    }

    [Fact]
    public async Task DisabledOwnerMaintenanceCannotOvertakeAnActiveLeaseOrLoseItsRestoredUnmarkedReceipt()
    {
        var owner = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        owner.SetPermission(Jellyfin.Database.Implementations.Enums.PermissionKind.IsDisabled, true);
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username), ProviderIds = new() { [RecommendationPlaylistService.ManagedOwnerProviderKey] = owner.Id.ToString("N") } };
        var partial = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id };
        var items = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent, [partial.Id] = partial };
        ArrangeOwnedInventory(owner, items);
        var journal = new PlaylistCreationJournal(_recoveryDirectory);
        var attempt = journal.Begin(owner.Id, new HashSet<Guid> { incumbent.Id });
        journal.RecordReturned(owner.Id, attempt.Id, partial.Id);
        partial.ProviderIds[RecommendationPlaylistService.CreationAttemptProviderKey] = attempt.Id.ToString("N");
        var service = CreateSut();
        using var current = await OwnerOperations(service).EnterAsync(owner.Id, TestContext.Current.CancellationToken);
        Assert.Equal(0, (await service.UpdatePlaylistsForAllUsersAsync([], TestContext.Current.CancellationToken)).OldPlaylistsRemoved);
        Assert.Equal(2, items.Count);
        _libraryManagerMock.Verify(manager => manager.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()), Times.Never);
        current.Dispose();
        await service.UpdatePlaylistsForAllUsersAsync([], TestContext.Current.CancellationToken);
        Assert.Empty(items);
        _libraryManagerMock.Verify(manager => manager.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()), Times.Exactly(2));
    }

    private static PlaylistOwnerOperations OwnerOperations(RecommendationPlaylistService service)
        => (PlaylistOwnerOperations)typeof(RecommendationPlaylistService).GetField("_ownerOperations", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(service)!;

    [Fact]
    public async Task ASecondRecoveryOrSyncCannotOvertakeAPausedPreservationAndMarkANewManagedReplacementAsPreserved()
    {
        var owner = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var partial = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = "unknown partial" };
        var replacement = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = incumbent.Name };
        var items = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent };
        ArrangeOwnedInventory(owner, items);
        var failing = true;
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns(() =>
        {
            if (failing) { items[partial.Id] = partial; return Task.FromException<PlaylistCreationResult>(new IOException("registered without returned ID")); }
            items[replacement.Id] = replacement;
            return Task.FromResult(new PlaylistCreationResult(replacement.Id.ToString()));
        });
        var service = CreateSut();
        var result = CreateResult(owner.Id, owner.Username, 1);
        Assert.Equal(1, (await service.UpdatePlaylistsForAllUsersAsync([result], TestContext.Current.CancellationToken)).PlaylistsFailed);
        failing = false;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var preservationWrites = 0;
        _libraryManagerMock.Setup(manager => manager.UpdateItemAsync(It.IsAny<BaseItem>(), It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>())).Returns(async (BaseItem item, BaseItem _, ItemUpdateType _, CancellationToken token) =>
        {
            if (item.ProviderIds.ContainsKey(RecommendationPlaylistService.PreservedPlaylistProviderKey) && Interlocked.Increment(ref preservationWrites) == 1)
            {
                entered.TrySetResult();
                await release.Task.WaitAsync(token);
            }
        });
        var first = service.ResolveDeferredCreationAsync(owner.Id, TestContext.Current.CancellationToken);
        Task<bool>? second = null;
        Task<PlaylistSyncResult>? sync = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            second = service.ResolveDeferredCreationAsync(owner.Id, TestContext.Current.CancellationToken);
            sync = service.UpdatePlaylistsForAllUsersAsync([result], TestContext.Current.CancellationToken);
            Assert.False(second.IsCompleted);
            Assert.False(sync.IsCompleted);
        }
        finally
        {
            release.TrySetResult();
            await first.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            if (second is not null) await second.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            if (sync is not null) await sync.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        }

        Assert.True(await first);
        Assert.False(await second);
        Assert.Equal(1, (await sync).PlaylistsCreated);
        Assert.True(partial.ProviderIds.ContainsKey(RecommendationPlaylistService.PreservedPlaylistProviderKey));
        Assert.False(replacement.ProviderIds.ContainsKey(RecommendationPlaylistService.PreservedPlaylistProviderKey));
        Assert.Equal(owner.Id.ToString("N"), replacement.ProviderIds[RecommendationPlaylistService.ManagedOwnerProviderKey]);
    }

    [Fact]
    public async Task DetachedMarkedInventoryCannotRecreateAnotherOwnersCompletedRecoveryGate()
    {
        var ownerA = new User("owner A", "test", "test");
        var ownerB = new User("owner B", "test", "test");
        var items = new System.Collections.Concurrent.ConcurrentDictionary<Guid, MediaBrowser.Controller.Playlists.Playlist>();
        ArrangeIndependentOwners([ownerA, ownerB], items);
        var failCompletion = true;
        var replaySnapshot = false;
        PlaylistCreationJournal.Attempt[]? detached = null;
        var service = CreateSut(delete: path =>
        {
            if (failCompletion) throw new IOException("completion temporarily unavailable");
            File.Delete(path);
        }, read: inventory => Volatile.Read(ref replaySnapshot) ? detached! : inventory);
        var inputB = CreateResult(ownerB.Id, ownerB.Username, 1);
        Assert.Equal(1, (await service.UpdatePlaylistsForAllUsersAsync([inputB], TestContext.Current.CancellationToken)).PlaylistsFailed);
        var journal = Assert.IsType<PlaylistCreationJournal>(typeof(RecommendationPlaylistService).GetField("_creationJournal", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(service));
        detached = journal.Pending();
        var stale = Assert.Single(detached, attempt => attempt.Owner == ownerB.Id);
        Assert.True(stale.Marked);
        failCompletion = false;
        Assert.True(await service.ResolveDeferredCreationAsync(ownerB.Id, TestContext.Current.CancellationToken));
        Assert.Null(journal.Get(ownerB.Id));
        var parked = _recoveryDirectory + "-parked";
        Directory.Move(_recoveryDirectory, parked);
        var replayCalls = 0;
        var restoredService = CreateSut(read: inventory =>
        {
            if (!replaySnapshot) return inventory;
            replayCalls++;
            Assert.Empty(inventory);
            Assert.Equal(stale.Id, Assert.Single(detached).Id);
            return detached;
        });
        try
        {
            typeof(RecommendationPlaylistService).GetMethod("EnsureCreationRecovery", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(restoredService, null);
            Directory.Move(parked, _recoveryDirectory);
            replaySnapshot = true;
            Assert.Equal(1, (await restoredService.UpdatePlaylistsForAllUsersAsync([CreateResult(ownerA.Id, ownerA.Username, 1)], TestContext.Current.CancellationToken)).PlaylistsCreated);
            Assert.Equal(1, replayCalls);
            Assert.False(await restoredService.ResolveDeferredCreationAsync(ownerB.Id, TestContext.Current.CancellationToken));
            replaySnapshot = false;
            var next = await restoredService.UpdatePlaylistsForAllUsersAsync([inputB], TestContext.Current.CancellationToken);
            Assert.Equal(1, next.PlaylistsCreated);
            Assert.Equal(0, next.PlaylistsFailed);
            _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.Is<PlaylistCreationRequest>(request => request.UserId == ownerA.Id)), Times.Once);
            _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.Is<PlaylistCreationRequest>(request => request.UserId == ownerB.Id)), Times.Exactly(2));
            Assert.False(await restoredService.ResolveDeferredCreationAsync(ownerB.Id, TestContext.Current.CancellationToken));
            Assert.Empty(new PlaylistCreationJournal(_recoveryDirectory).Pending());
        }
        finally
        {
            if (Directory.Exists(parked)) Directory.Move(parked, _recoveryDirectory);
        }
    }

    private void ArrangeIndependentOwners(User[] owners, System.Collections.Concurrent.ConcurrentDictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> items)
    {
        _userManagerMock.Setup(manager => manager.GetUsers()).Returns(owners);
        foreach (var owner in owners) _userManagerMock.Setup(manager => manager.GetUserById(owner.Id)).Returns(owner);
        _libraryManagerMock.Setup(manager => manager.GetItemById(It.IsAny<Guid>())).Returns((Guid id) => items.GetValueOrDefault(id));
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) =>
            items.Values.Where(item => query.User is null || item.OwnerUserId == query.User.Id).Cast<BaseItem>().ToArray());
        _libraryManagerMock.Setup(manager => manager.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>())).Callback<BaseItem, DeleteOptions>((item, options) => items.TryRemove(item.Id, out _));
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns((PlaylistCreationRequest request) =>
        {
            var playlist = new MediaBrowser.Controller.Playlists.Playlist
            {
                Id = Guid.NewGuid(), OwnerUserId = request.UserId, Name = request.Name,
                LinkedChildren = request.ItemIdList.Select(id => LinkedChild.Create(new Movie { Id = id })).ToArray()
            };
            items[playlist.Id] = playlist;
            return Task.FromResult(new PlaylistCreationResult(playlist.Id.ToString()));
        });
    }

    [Fact]
    public async Task CreationCompletionSerializesImportsWithoutCrossOwnerLeaseDeadlock()
    {
        var ownerA = new User("owner A", "test", "test");
        var ownerB = new User("owner B", "test", "test");
        var items = new System.Collections.Concurrent.ConcurrentDictionary<Guid, MediaBrowser.Controller.Playlists.Playlist>();
        ArrangeIndependentOwners([ownerA, ownerB], items);
        var failCompletion = true;
        var pauseCompletion = false;
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        var service = CreateSut(delete: path =>
        {
            if (failCompletion) throw new IOException("completion temporarily unavailable");
            if (pauseCompletion && Path.GetFileName(path) == ownerB.Id.ToString("N") + ".json")
            {
                entered.TrySetResult();
                Assert.True(release.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
            }

            File.Delete(path);
        });
        var inputB = CreateResult(ownerB.Id, ownerB.Username, 1);
        Assert.Equal(1, (await service.UpdatePlaylistsForAllUsersAsync([inputB], TestContext.Current.CancellationToken)).PlaylistsFailed);
        failCompletion = false;
        pauseCompletion = true;
        var recovery = Task.Run(() => service.ResolveDeferredCreationAsync(ownerB.Id, TestContext.Current.CancellationToken), TestContext.Current.CancellationToken);
        Task<PlaylistSyncResult>? syncA = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            var gate = Assert.IsType<System.Threading.Lock>(typeof(RecommendationPlaylistService).GetField("_recoveryInitializationGate", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(service), exactMatch: false);
            var acquired = gate.TryEnter();
            if (acquired) gate.Exit();
            Assert.False(acquired);
            var contended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            service.RecoveryGateContended = () => contended.TrySetResult();
            syncA = Task.Run(async () =>
            {
                return await service.UpdatePlaylistsForAllUsersAsync([CreateResult(ownerA.Id, ownerA.Username, 1)], TestContext.Current.CancellationToken);
            }, TestContext.Current.CancellationToken);
            await contended.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            Assert.False(syncA.IsCompleted);
            release.Set();
            Assert.True(await recovery.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
            Assert.Equal(1, (await syncA.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken)).PlaylistsCreated);
            pauseCompletion = false;
            Assert.Equal(1, (await service.UpdatePlaylistsForAllUsersAsync([inputB], TestContext.Current.CancellationToken)).PlaylistsCreated);
            _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.Is<PlaylistCreationRequest>(request => request.UserId == ownerA.Id)), Times.Once);
            _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.Is<PlaylistCreationRequest>(request => request.UserId == ownerB.Id)), Times.Exactly(2));
            Assert.False(await service.ResolveDeferredCreationAsync(ownerB.Id, TestContext.Current.CancellationToken));
        }
        finally
        {
            release.Set();
            await recovery.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            if (syncA is not null) await syncA.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        }
    }

    [Theory]
    [InlineData("sync")]
    [InlineData("recovery")]
    [InlineData("remove-all")]
    public async Task PublicRecoveryGateWaitCancelsBeforeAnotherOwnersDurableCompletionIsReleased(string operation)
    {
        var ownerA = new User("owner A", "test", "test");
        var ownerB = new User("owner B", "test", "test");
        var items = new System.Collections.Concurrent.ConcurrentDictionary<Guid, MediaBrowser.Controller.Playlists.Playlist>();
        ArrangeIndependentOwners([ownerA, ownerB], items);
        var journal = new PlaylistCreationJournal(_recoveryDirectory);
        var attemptA = journal.Begin(ownerA.Id, new HashSet<Guid>());
        journal.Begin(ownerB.Id, new HashSet<Guid>());
        var pathA = Path.Join(_recoveryDirectory, ownerA.Id.ToString("N") + ".json");
        var original = await File.ReadAllTextAsync(pathA, TestContext.Current.CancellationToken);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var contended = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var service = CreateSut(delete: path =>
        {
            if (Path.GetFileName(path) == ownerB.Id.ToString("N") + ".json")
            {
                entered.TrySetResult();
                Assert.True(release.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
            }

            File.Delete(path);
        });
        var completingB = Task.Run(() => service.ResolveDeferredCreationAsync(ownerB.Id, TestContext.Current.CancellationToken), TestContext.Current.CancellationToken);
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            service.RecoveryGateContended = () => contended.TrySetResult();
            Task waitingA = operation switch
            {
                "sync" => service.UpdatePlaylistsForAllUsersAsync([CreateResult(ownerA.Id, ownerA.Username, 1)], cancellation.Token),
                "recovery" => service.ResolveDeferredCreationAsync(ownerA.Id, cancellation.Token),
                _ => service.RemoveAllRecommendationPlaylistsAsync(cancellation.Token)
            };
            await contended.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waitingA.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
            Assert.False(completingB.IsCompleted);
            Assert.Equal(original, await File.ReadAllTextAsync(pathA, TestContext.Current.CancellationToken));
            Assert.False(File.Exists(Path.Join(_recoveryDirectory, ownerA.Id.ToString("N") + ".guard")));
            _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()), Times.Never);
            _libraryManagerMock.Verify(manager => manager.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()), Times.Never);
            release.Set();
            Assert.True(await completingB.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
            Assert.Equal(attemptA.Id, new PlaylistCreationJournal(_recoveryDirectory).Get(ownerA.Id)!.Id);
            Assert.True(await service.ResolveDeferredCreationAsync(ownerA.Id, TestContext.Current.CancellationToken));
        }
        finally
        {
            release.Set();
            await completingB.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        }
    }

    [Theory]
    [InlineData("success")]
    [InlineData("cancel")]
    [InlineData("first-write-fails")]
    public async Task APublicSyncWaitsForAnotherOwnersFirstWriteWithoutImportingItsReservation(string outcome)
    {
        var ownerA = new User("owner A", "test", "test");
        var ownerB = new User("owner B", "test", "test");
        var items = new System.Collections.Concurrent.ConcurrentDictionary<Guid, MediaBrowser.Controller.Playlists.Playlist>();
        ArrangeIndependentOwners([ownerA, ownerB], items);
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var writes = 0;
        var service = CreateSut(write: (path, text) => WriteGatedFirstCreation(path, text, ownerA.Id, outcome, writing, release, ref writes));
        service.RecoveryGateContended = () => waiting.TrySetResult();
        var inputA = CreateResult(ownerA.Id, ownerA.Username, 1);
        var inputB = CreateResult(ownerB.Id, ownerB.Username, 1);
        var syncA = Task.Run(() => service.UpdatePlaylistsForAllUsersAsync([inputA], TestContext.Current.CancellationToken), TestContext.Current.CancellationToken);
        Task<PlaylistSyncResult>? syncB = null;
        try
        {
            await writing.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            syncB = service.UpdatePlaylistsForAllUsersAsync([inputB], cancellation.Token);
            await waiting.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            Assert.False(syncA.IsCompleted);
            Assert.False(syncB.IsCompleted);
            Assert.False(File.Exists(Path.Join(_recoveryDirectory, ownerB.Id.ToString("N") + ".json")));
            _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()), Times.Never);
            if (outcome == "cancel")
            {
                await cancellation.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => syncB.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
                Assert.False(syncA.IsCompleted);
                _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()), Times.Never);
            }

            release.Set();
            var resultA = await syncA.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            Assert.Equal(outcome == "first-write-fails" ? 1 : 0, resultA.PlaylistsFailed);
            Assert.Equal(outcome == "first-write-fails" ? 0 : 1, resultA.PlaylistsCreated);
            var resultB = outcome == "cancel"
                ? await service.UpdatePlaylistsForAllUsersAsync([inputB], TestContext.Current.CancellationToken)
                : await syncB.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            Assert.Equal(1, resultB.PlaylistsCreated);
            Assert.Equal(0, resultB.PlaylistsFailed);
            if (outcome == "first-write-fails")
            {
                Assert.Equal(1, (await service.UpdatePlaylistsForAllUsersAsync([inputA], TestContext.Current.CancellationToken)).PlaylistsCreated);
            }

            Assert.Equal(2, items.Count);
            var restored = new PlaylistCreationJournal(_recoveryDirectory);
            Assert.Empty(restored.Pending());
            var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
            var live = Assert.IsType<PlaylistCreationJournal>(typeof(RecommendationPlaylistService).GetField("_creationJournal", flags)!.GetValue(service));
            var bytes = typeof(PlaylistCreationJournal).GetField("_bytes", flags)!;
            Assert.Equal(bytes.GetValue(restored), bytes.GetValue(live));
            _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.Is<PlaylistCreationRequest>(request => request.UserId == ownerA.Id)), Times.Once);
            _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.Is<PlaylistCreationRequest>(request => request.UserId == ownerB.Id)), Times.Once);
        }
        finally
        {
            release.Set();
            await syncA.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            if (syncB is not null && outcome != "cancel") await syncB.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        }
    }

    private void WriteGatedFirstCreation(string path, string text, Guid owner, string outcome, TaskCompletionSource writing, ManualResetEventSlim release, ref int writes)
    {
        if (Path.GetFileName(path) == owner.ToString("N") + ".json" && Interlocked.Increment(ref writes) == 1)
        {
            if (outcome == "first-write-fails") Directory.CreateDirectory(_recoveryDirectory);
            else Jellyfin.Plugin.JellyfinHelper.Services.Common.AtomicFile.WriteAllText(path, text);
            writing.TrySetResult();
            Assert.True(release.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
            if (outcome == "first-write-fails")
            {
                throw new IOException("first durable write failed after creating its directory");
            }

            return;
        }

        Jellyfin.Plugin.JellyfinHelper.Services.Common.AtomicFile.WriteAllText(path, text);
    }

    [Fact]
    public async Task FailedDurableCreationAdmissionNeverCallsTheHostOrRemovesTheIncumbent()
    {
        var owner = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var items = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent };
        ArrangeOwnedInventory(owner, items);
        var service = CreateSut(write: (_, _) => throw new IOException("journal unavailable"));
        Assert.Equal(1, (await service.UpdatePlaylistsForAllUsersAsync([CreateResult(owner.Id, owner.Username, 1)], TestContext.Current.CancellationToken)).PlaylistsFailed);
        Assert.Single(items);
        _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()), Times.Never);
        _libraryManagerMock.Verify(manager => manager.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()), Times.Never);
    }

    [Fact]
    public async Task CancelledOwnerCompletionCannotMutateAfterAnotherOwnerReleasesTheRecoveryGate()
    {
        var ownerA = new User("owner A", "test", "test");
        var ownerB = new User("owner B", "test", "test");
        ArrangeIndependentOwners([ownerA, ownerB], new System.Collections.Concurrent.ConcurrentDictionary<Guid, MediaBrowser.Controller.Playlists.Playlist>());
        var original = new PlaylistCreationJournal(_recoveryDirectory);
        var attemptA = original.Begin(ownerA.Id, new HashSet<Guid>());
        original.Begin(ownerB.Id, new HashSet<Guid>());
        var pathA = Path.Join(_recoveryDirectory, ownerA.Id.ToString("N") + ".json");
        var contentsA = await File.ReadAllTextAsync(pathA, TestContext.Current.CancellationToken);
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var releaseA = new ManualResetEventSlim();
        using var releaseB = new ManualResetEventSlim();
        var inspectedA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var heldB = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var contendedA = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var service = CreateSut(libraryServices: new PlaylistLibraryServices(null, null)
        {
            OwnedPlaylists = owner =>
            {
                if (owner == ownerA.Id)
                {
                    inspectedA.TrySetResult();
                    Assert.True(releaseA.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
                }

                return [];
            }
        }, delete: path =>
        {
            if (Path.GetFileName(path) == ownerB.Id.ToString("N") + ".json")
            {
                heldB.TrySetResult();
                Assert.True(releaseB.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
            }

            File.Delete(path);
        });
        var recoveryA = Task.Run(() => service.ResolveDeferredCreationAsync(ownerA.Id, cancellation.Token), TestContext.Current.CancellationToken);
        Task<bool>? recoveryB = null;
        try
        {
            await inspectedA.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            recoveryB = Task.Run(() => service.ResolveDeferredCreationAsync(ownerB.Id, TestContext.Current.CancellationToken), TestContext.Current.CancellationToken);
            await heldB.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            service.RecoveryGateContended = () => contendedA.TrySetResult();
            releaseA.Set();
            await contendedA.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            await cancellation.CancelAsync();
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => recoveryA.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
            Assert.False(recoveryB.IsCompleted);
            releaseB.Set();
            Assert.True(await recoveryB.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
            Assert.Equal(contentsA, await File.ReadAllTextAsync(pathA, TestContext.Current.CancellationToken));
            Assert.False(File.Exists(Path.Join(_recoveryDirectory, ownerA.Id.ToString("N") + ".guard")));
            var gates = Assert.IsType<System.Collections.Concurrent.ConcurrentDictionary<Guid, HashSet<Guid>>>(typeof(RecommendationPlaylistService).GetField("_uncertainCreations", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(service));
            Assert.True(gates.ContainsKey(ownerA.Id));
            Assert.False(gates.ContainsKey(ownerB.Id));
            Assert.Equal(attemptA.Id, new PlaylistCreationJournal(_recoveryDirectory).Get(ownerA.Id)!.Id);
            Assert.True(await service.ResolveDeferredCreationAsync(ownerA.Id, TestContext.Current.CancellationToken));
            Assert.Empty(gates);
        }
        finally
        {
            releaseA.Set();
            releaseB.Set();
            try { await recoveryA.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken); }
            catch (OperationCanceledException exception) when (cancellation.IsCancellationRequested && exception.CancellationToken == cancellation.Token)
            {
                Assert.True(recoveryA.IsCanceled);
            }
            if (recoveryB is not null) await recoveryB.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public void PreCreateInventoryLeavesRoomForOneReplacementAndCompletionPersistsTheLegacyDeletionGuard()
    {
        var directory = Path.Join(_recoveryDirectory, "inventory-headroom");
        var owner = Guid.NewGuid();
        var baseline = Enumerable.Range(0, 4095).Select(_ => Guid.NewGuid()).ToHashSet();
        var journal = new PlaylistCreationJournal(directory);
        var attempt = journal.Begin(owner, baseline);
        var returned = Guid.NewGuid();
        Assert.Equal(4096, baseline.Append(returned).Count());
        journal.RecordReturned(owner, attempt.Id, returned);
        journal.RecordMarked(owner, attempt.Id);
        Assert.True(journal.Complete(owner, attempt.Id, cancellationToken: TestContext.Current.CancellationToken));
        var restored = new PlaylistCreationJournal(directory);
        Assert.Empty(restored.Pending());
        Assert.False(restored.AllowsLegacyDeletion(owner, Guid.NewGuid()));
        Assert.Throws<IOException>(() => restored.Begin(Guid.NewGuid(), baseline.Append(returned).ToHashSet()));
        Assert.Empty(restored.Pending());
    }

    [Fact]
    public async Task AHostRegistrationDuringGateReleaseCannotAcquireLegacyNameDeletionPermissionAfterRestart()
    {
        var owner = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var late = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = incumbent.Name };
        var inventory = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent };
        ArrangeOwnedInventory(owner, inventory);
        new PlaylistCreationJournal(_recoveryDirectory).Begin(owner.Id, new HashSet<Guid> { incumbent.Id });
        var service = CreateSut(delete: path => { inventory[late.Id] = late; File.Delete(path); });
        Assert.True(await service.ResolveDeferredCreationAsync(owner.Id, TestContext.Current.CancellationToken));
        var restarted = CreateSut();
        await restarted.UpdatePlaylistsForAllUsersAsync([CreateResult(owner.Id, owner.Username, 0)], TestContext.Current.CancellationToken);
        Assert.Equal(late.Id, Assert.Single(inventory.Keys));
        Assert.Empty(late.ProviderIds);
        _libraryManagerMock.Verify(manager => manager.DeleteItem(It.Is<BaseItem>(item => item.Id == late.Id), It.IsAny<DeleteOptions>()), Times.Never);
    }

    [Theory]
    [InlineData(true, false, false, false)]
    [InlineData(false, false, false, true)]
    [InlineData(true, true, false, true)]
    [InlineData(true, false, true, true)]
    public void ACapturedCleanupSnapshotCannotBorrowAnOlderJournalPermissionForAReusedPlaylistId(bool snapshot, bool managed, bool removeAll, bool deleted)
    {
        var owner = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        var reused = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        if (managed) reused.ProviderIds[RecommendationPlaylistService.ManagedOwnerProviderKey] = owner.Id.ToString("N");
        var journal = new PlaylistCreationJournal(_recoveryDirectory);
        var attempt = journal.Begin(owner.Id, new HashSet<Guid> { reused.Id });
        Assert.True(journal.Complete(owner.Id, attempt.Id, cancellationToken: TestContext.Current.CancellationToken));
        Assert.True(journal.AllowsLegacyDeletion(owner.Id, reused.Id));
        ArrangeOwnedInventory(owner, new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [reused.Id] = reused });
        var service = CreateSut();
        var removed = (int)typeof(RecommendationPlaylistService).GetMethod("RemoveUserPlaylistsExcept", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!
            .Invoke(service, [owner.Id, null, TestContext.Current.CancellationToken, false, snapshot ? new HashSet<Guid>() : null, removeAll])!;
        Assert.Equal(deleted ? 1 : 0, removed);
        _libraryManagerMock.Verify(manager => manager.DeleteItem(It.Is<BaseItem>(item => item.Id == reused.Id), It.IsAny<DeleteOptions>()), deleted ? Times.Once() : Times.Never());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void InactiveRollbackRequiresBothACurrentReceiptAndCurrentOwnerInactivity(bool obsolete, bool reenabled)
    {
        var owner = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        owner.SetPermission(Jellyfin.Database.Implementations.Enums.PermissionKind.IsDisabled, !reenabled);
        var playlist = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id };
        var inventory = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [playlist.Id] = playlist };
        ArrangeOwnedInventory(owner, inventory);
        var journal = new PlaylistCreationJournal(_recoveryDirectory);
        var attempt = journal.Begin(owner.Id, new HashSet<Guid>());
        journal.RecordReturned(owner.Id, attempt.Id, playlist.Id);
        playlist.ProviderIds[RecommendationPlaylistService.CreationAttemptProviderKey] = attempt.Id.ToString("N");
        var service = CreateSut();
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var receipts = (System.Collections.Concurrent.ConcurrentDictionary<Guid, Guid>)typeof(RecommendationPlaylistService).GetField("_unmarkedReplacements", flags)!.GetValue(service)!;
        receipts[playlist.Id] = owner.Id;
        if (obsolete)
        {
            var stale = new KeyValuePair<Guid, Guid>(playlist.Id, owner.Id);
            receipts.TryRemove(playlist.Id, out _);
            typeof(RecommendationPlaylistService).GetMethod("ClearUnmarkedReplacement", flags)!.Invoke(service, [stale]);
        }
        else
        {
            typeof(RecommendationPlaylistService).GetMethod("ClearInactiveUnmarkedReplacements", flags)!.Invoke(service, [new HashSet<Guid> { owner.Id }, new HashSet<Guid> { owner.Id }, TestContext.Current.CancellationToken]);
        }

        _libraryManagerMock.Verify(manager => manager.DeleteItem(It.Is<BaseItem>(item => item.Id == playlist.Id), It.IsAny<DeleteOptions>()), !obsolete && !reenabled ? Times.Once() : Times.Never());
    }

    [Fact]
    public async Task CreationAdmissionReservesTheReturnedIdentityAndDoesNotCallTheHostWhenOnlyTheBeginStateWouldFit()
    {
        var owner = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var inventory = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent };
        ArrangeOwnedInventory(owner, inventory);
        var prototype = new PlaylistCreationJournal.Attempt(Guid.NewGuid(), owner.Id, System.Collections.Immutable.ImmutableArray.Create(incumbent.Id));
        var begin = System.Text.Encoding.UTF8.GetByteCount(System.Text.Json.JsonSerializer.Serialize(prototype, Jellyfin.Plugin.JellyfinHelper.Services.JsonDefaults.Options));
        var complete = System.Text.Encoding.UTF8.GetByteCount(System.Text.Json.JsonSerializer.Serialize(prototype with { ReturnedId = Guid.NewGuid() }, Jellyfin.Plugin.JellyfinHelper.Services.JsonDefaults.Options));
        Assert.True(complete > begin);
        var service = CreateSut(journalBudget: begin);
        Assert.Equal(1, (await service.UpdatePlaylistsForAllUsersAsync([CreateResult(owner.Id, owner.Username, 1)], TestContext.Current.CancellationToken)).PlaylistsFailed);
        _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()), Times.Never);
        Assert.Equal(incumbent.Id, Assert.Single(inventory.Keys));
        var journal = new PlaylistCreationJournal(Path.Join(_recoveryDirectory, "bounded"), byteBudget: complete + 65);
        var attempt = journal.Begin(owner.Id, new HashSet<Guid> { incumbent.Id });
        var returned = journal.RecordReturned(owner.Id, attempt.Id, Guid.NewGuid());
        var marked = journal.RecordMarked(owner.Id, attempt.Id);
        Assert.Equal(attempt.ReservedBytes, returned.ReservedBytes);
        Assert.Equal(attempt.ReservedBytes, marked.ReservedBytes);
        Assert.Throws<IOException>(() => journal.Begin(Guid.NewGuid(), new HashSet<Guid>()));
        Assert.True(journal.Complete(owner.Id, attempt.Id, cancellationToken: TestContext.Current.CancellationToken));
        Assert.NotNull(journal.Begin(Guid.NewGuid(), new HashSet<Guid>()));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task APostJournalSeriesRecheckKeepsTheRankedOriginAndEitherAdvancesTheEpisodeOrCommitsConfirmedEmptyCleanup(int playedAfterAdmission)
    {
        var owner = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var replacement = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id };
        var playlists = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent };
        ArrangeOwnedInventory(owner, playlists);
        var series = new Series { Id = Guid.NewGuid(), Path = "/media/series" };
        var first = new Episode { Id = Guid.NewGuid(), SeriesId = series.Id, ParentIndexNumber = 1, IndexNumber = 1, Path = "/media/series/1.mkv" };
        var next = new Episode { Id = Guid.NewGuid(), SeriesId = series.Id, ParentIndexNumber = 1, IndexNumber = 2, Path = "/media/series/2.mkv" };
        foreach (var item in new BaseItem[] { series, first, next }) _libraryManagerMock.Setup(library => library.GetItemById(item.Id)).Returns(item);
        _libraryManagerMock.Setup(library => library.GetItemIds(It.IsAny<InternalItemsQuery>())).Returns([series.Id, first.Id, next.Id]);
        _libraryManagerMock.Setup(library => library.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => query.IncludeItemTypes.Contains(Jellyfin.Data.Enums.BaseItemKind.Episode) ? [first, next] : playlists.Values.Cast<BaseItem>().ToArray());
        var played = 0;
        var data = new Mock<IUserDataManager>();
        data.Setup(manager => manager.GetUserData(owner, It.IsAny<BaseItem>())).Returns((Jellyfin.Database.Implementations.Entities.User _, BaseItem item) => new UserItemData { Key = "playback", Played = item.Id == first.Id ? played >= 1 : item.Id == next.Id && played >= 2 });
        Guid[]? linked = null;
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns((PlaylistCreationRequest request) =>
        {
            linked = request.ItemIdList.ToArray();
            playlists[replacement.Id] = replacement;
            return Task.FromResult(new PlaylistCreationResult(replacement.Id.ToString()));
        });
        var service = CreateSut(data.Object, write: (path, contents) =>
        {
            Jellyfin.Plugin.JellyfinHelper.Services.Common.AtomicFile.WriteAllText(path, contents);
            played = playedAfterAdmission;
        });
        var result = await service.UpdatePlaylistsForAllUsersAsync([new RecommendationResult { UserId = owner.Id, UserName = owner.Username, Recommendations = [new() { ItemId = series.Id, ItemType = "Series" }] }], TestContext.Current.CancellationToken);
        Assert.Equal(0, result.PlaylistsFailed);
        Assert.Equal(playedAfterAdmission == 2 ? 0 : 1, result.PlaylistsCreated);
        if (playedAfterAdmission == 2)
        {
            Assert.Null(linked);
            Assert.Empty(playlists);
            Assert.Equal(1, result.OldPlaylistsRemoved);
        }
        else
        {
            Assert.Equal(playedAfterAdmission == 1 ? next.Id : first.Id, Assert.Single(linked!));
        }
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    public async Task ReplacementCommitCountsOnlyPersistedEntriesAndAnEmptyHostResultKeepsTheIncumbent(int actuallyAdded)
    {
        var owner = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var replacement = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id };
        var playlists = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent };
        ArrangeOwnedInventory(owner, playlists, hostPopulatesEntries: false);
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns((PlaylistCreationRequest request) =>
        {
            replacement.LinkedChildren = request.ItemIdList.Take(actuallyAdded).Select(id => LinkedChild.Create(new Movie { Id = id })).ToArray();
            playlists[replacement.Id] = replacement;
            return Task.FromResult(new PlaylistCreationResult(replacement.Id.ToString()));
        });
        var result = await CreateSut().UpdatePlaylistsForAllUsersAsync([CreateResult(owner.Id, owner.Username, 2)], TestContext.Current.CancellationToken);
        Assert.Equal(actuallyAdded, result.TotalItemsAdded);
        Assert.Equal(actuallyAdded == 0 ? 0 : 1, result.PlaylistsCreated);
        Assert.Equal(actuallyAdded == 0 ? 1 : 0, result.PlaylistsFailed);
        Assert.Equal(actuallyAdded == 0 ? incumbent.Id : replacement.Id, Assert.Single(playlists.Keys));
        if (actuallyAdded == 0) _libraryManagerMock.Verify(manager => manager.UpdateItemAsync(replacement, It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnexpectedOrOversizedPersistedEntriesCannotCountAsACommitOrRemoveTheIncumbent(bool oversized)
    {
        var owner = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var invalid = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = incumbent.Name };
        var healthy = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = incumbent.Name };
        var inventory = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent };
        ArrangeOwnedInventory(owner, inventory, hostPopulatesEntries: false);
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns((PlaylistCreationRequest request) =>
        {
            IEnumerable<Guid> linked = oversized ? Enumerable.Repeat(request.ItemIdList[0], request.ItemIdList.Count + 1) : [Guid.NewGuid()];
            invalid.LinkedChildren = linked.Select(id => LinkedChild.Create(new Movie { Id = id })).ToArray();
            inventory[invalid.Id] = invalid;
            return Task.FromResult(new PlaylistCreationResult(invalid.Id.ToString()));
        });
        var service = CreateSut();
        var input = CreateResult(owner.Id, owner.Username, 2);

        var failed = await service.UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken);
        Assert.Equal(1, failed.PlaylistsFailed);
        Assert.Equal(0, failed.PlaylistsCreated);
        Assert.Equal(0, failed.TotalItemsAdded);
        Assert.Equal(0, failed.OldPlaylistsRemoved);
        Assert.Equal(2, inventory.Count);
        Assert.Empty(invalid.ProviderIds);
        _libraryManagerMock.Verify(manager => manager.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()), Times.Never);
        _libraryManagerMock.Verify(manager => manager.UpdateItemAsync(invalid, It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>()), Times.Never);

        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns((PlaylistCreationRequest request) =>
        {
            healthy.LinkedChildren = request.ItemIdList.Select(id => LinkedChild.Create(new Movie { Id = id })).ToArray();
            inventory[healthy.Id] = healthy;
            return Task.FromResult(new PlaylistCreationResult(healthy.Id.ToString()));
        });
        var recovered = await service.UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken);
        Assert.Equal(1, recovered.PlaylistsCreated);
        Assert.Equal(0, recovered.PlaylistsFailed);
        Assert.Equal(2, recovered.TotalItemsAdded);
        Assert.Equal(healthy.Id, Assert.Single(inventory.Keys));
        _libraryManagerMock.Verify(manager => manager.DeleteItem(invalid, It.IsAny<DeleteOptions>()), Times.Once);
        _playlistManagerMock.Verify(manager => manager.SavePlaylistFile(It.IsAny<MediaBrowser.Controller.Playlists.Playlist>()), Times.Never);
    }

    [Fact]
    public async Task AManualIdReuseAfterTheDurableMarkCannotReleaseTheCreationGateOrRemoveTheIncumbent()
    {
        var owner = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var registered = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = incumbent.Name };
        var manual = new MediaBrowser.Controller.Playlists.Playlist { Id = registered.Id, OwnerUserId = owner.Id, Name = incumbent.Name };
        var inventory = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent };
        ArrangeOwnedInventory(owner, inventory);
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns(() =>
        {
            inventory[registered.Id] = registered;
            return Task.FromResult(new PlaylistCreationResult(registered.Id.ToString()));
        });
        var service = CreateSut(write: (path, contents) =>
        {
            Jellyfin.Plugin.JellyfinHelper.Services.Common.AtomicFile.WriteAllText(path, contents);
            using var document = System.Text.Json.JsonDocument.Parse(contents);
            if (document.RootElement.GetProperty("marked").GetBoolean()) inventory[manual.Id] = manual;
        });
        var input = CreateResult(owner.Id, owner.Username, 1);

        var result = await service.UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken);
        Assert.Equal(1, result.PlaylistsFailed);
        Assert.Equal(0, result.PlaylistsCreated);
        Assert.Equal(0, result.OldPlaylistsRemoved);
        Assert.Equal(2, inventory.Count);
        Assert.Same(manual, inventory[registered.Id]);
        Assert.Empty(manual.ProviderIds);
        Assert.Equal(1, (await service.UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken)).PlaylistsFailed);
        _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()), Times.Once);
        _libraryManagerMock.Verify(manager => manager.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()), Times.Never);
        _libraryManagerMock.Verify(manager => manager.UpdateItemAsync(It.Is<BaseItem>(item => ReferenceEquals(item, manual)), It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>()), Times.Never);
        _libraryManagerMock.Verify(manager => manager.UpdateItemAsync(It.Is<BaseItem>(item => ReferenceEquals(item, registered)), It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>()), Times.Once);
        Assert.True(new PlaylistCreationJournal(_recoveryDirectory).Get(owner.Id)!.Marked);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfirmedEmptyAfterAdmissionCannotEraseAnIncumbentWhileANewManualIdentityIsUnresolved(bool newManual)
    {
        var owner = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var manual = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = incumbent.Name };
        var inventory = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent };
        ArrangeOwnedInventory(owner, inventory);
        var movie = new Movie { Id = Guid.NewGuid(), Path = "/media/eligible.mkv" };
        _libraryManagerMock.Setup(manager => manager.GetItemById(movie.Id)).Returns(movie);
        var withdrawn = false;
        _libraryManagerMock.Setup(manager => manager.GetItemIds(It.IsAny<InternalItemsQuery>())).Returns(() => withdrawn ? [] : [movie.Id]);
        var data = new Mock<IUserDataManager>();
        data.Setup(manager => manager.GetUserData(owner, movie)).Returns(new UserItemData { Key = "unseen", Played = false });
        var service = CreateSut(data.Object, write: (path, contents) =>
        {
            Jellyfin.Plugin.JellyfinHelper.Services.Common.AtomicFile.WriteAllText(path, contents);
            withdrawn = true;
            if (newManual) inventory[manual.Id] = manual;
        });
        var result = await service.UpdatePlaylistsForAllUsersAsync([new RecommendationResult
        {
            UserId = owner.Id, UserName = owner.Username, Recommendations = [new() { ItemId = movie.Id, ItemType = "Movie" }]
        }], TestContext.Current.CancellationToken);

        Assert.Equal(0, result.PlaylistsCreated);
        Assert.Equal(0, result.TotalItemsAdded);
        Assert.Equal(newManual ? 1 : 0, result.PlaylistsFailed);
        Assert.Equal(newManual ? 0 : 1, result.OldPlaylistsRemoved);
        _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()), Times.Never);
        if (newManual)
        {
            Assert.Equal(2, inventory.Count);
            Assert.Empty(manual.ProviderIds);
            _libraryManagerMock.Verify(manager => manager.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()), Times.Never);
            Assert.NotNull(new PlaylistCreationJournal(_recoveryDirectory).Get(owner.Id));
        }
        else
        {
            Assert.Empty(inventory);
            Assert.Empty(new PlaylistCreationJournal(_recoveryDirectory).Pending());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedPreservationRestoresTheCachedMarkerAndCannotReleaseTheDurableCreationGate(bool cancelled)
    {
        var owner = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var manual = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = incumbent.Name, ProviderIds = new() { [RecommendationPlaylistService.PreservedPlaylistProviderKey] = "prior-nonmatching-marker" } };
        var playlists = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent };
        ArrangeOwnedInventory(owner, playlists);
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns(() =>
        {
            playlists[manual.Id] = manual;
            return Task.FromException<PlaylistCreationResult>(new IOException("registered before ID return"));
        });
        var fail = true;
        Exception preservationFailure = cancelled ? new OperationCanceledException("cancelled preservation") : new IOException("preservation failed");
        _libraryManagerMock.Setup(manager => manager.UpdateItemAsync(manual, It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>()))
            .Returns(() => fail ? Task.FromException(preservationFailure) : Task.CompletedTask);
        var service = CreateSut();
        var result = CreateResult(owner.Id, owner.Username, 1);
        Assert.Equal(1, (await service.UpdatePlaylistsForAllUsersAsync([result], TestContext.Current.CancellationToken)).PlaylistsFailed);
        if (cancelled) await Assert.ThrowsAsync<OperationCanceledException>(() => service.ResolveDeferredCreationAsync(owner.Id, TestContext.Current.CancellationToken));
        else Assert.False(await service.ResolveDeferredCreationAsync(owner.Id, TestContext.Current.CancellationToken));
        Assert.Equal("prior-nonmatching-marker", manual.ProviderIds[RecommendationPlaylistService.PreservedPlaylistProviderKey]);
        Assert.Equal(1, (await service.UpdatePlaylistsForAllUsersAsync([result], TestContext.Current.CancellationToken)).PlaylistsFailed);
        _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()), Times.Once);
        _libraryManagerMock.Verify(manager => manager.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()), Times.Never);
        fail = false;
        Assert.True(await service.ResolveDeferredCreationAsync(owner.Id, TestContext.Current.CancellationToken));
        _playlistManagerMock.Verify(manager => manager.SavePlaylistFile(manual), Times.Never);
    }

    [Fact]
    public async Task AManualPlaylistReusingTheReturnedIdAndOwnerAfterRestartCannotBeRolledBack()
    {
        var owner = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var manual = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = incumbent.Name };
        var playlists = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent, [manual.Id] = manual };
        ArrangeOwnedInventory(owner, playlists);
        var journal = new PlaylistCreationJournal(_recoveryDirectory);
        var attempt = journal.Begin(owner.Id, new HashSet<Guid> { incumbent.Id });
        journal.RecordReturned(owner.Id, attempt.Id, manual.Id);
        var restarted = CreateSut();
        Assert.Equal(0, await restarted.RemoveAllRecommendationPlaylistsAsync(TestContext.Current.CancellationToken));
        Assert.Equal(2, playlists.Count);
        Assert.True(await restarted.ResolveDeferredCreationAsync(owner.Id, TestContext.Current.CancellationToken));
        Assert.Equal(1, await restarted.RemoveAllRecommendationPlaylistsAsync(TestContext.Current.CancellationToken));
        Assert.Equal(manual.Id, Assert.Single(playlists.Keys));
        _libraryManagerMock.Verify(manager => manager.DeleteItem(manual, It.IsAny<DeleteOptions>()), Times.Never);
    }

    [Fact]
    public async Task APostReturnLookupCannotAdoptAManualReplacementThatReusedTheJustRegisteredId()
    {
        var owner = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var original = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = incumbent.Name };
        var manual = new MediaBrowser.Controller.Playlists.Playlist { Id = original.Id, OwnerUserId = owner.Id, Name = incumbent.Name };
        var inventory = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent };
        ArrangeOwnedInventory(owner, inventory, hostPopulatesEntries: false);
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns((PlaylistCreationRequest request) =>
        {
            original.LinkedChildren = request.ItemIdList.Select(id => LinkedChild.Create(new Movie { Id = id })).ToArray();
            inventory[original.Id] = original;
            SignalHostedRegistration(original, request);
            inventory[manual.Id] = manual;
            return Task.FromResult(new PlaylistCreationResult(original.Id.ToString()));
        });
        var result = await CreateSut().UpdatePlaylistsForAllUsersAsync([CreateResult(owner.Id, owner.Username, 1)], TestContext.Current.CancellationToken);
        Assert.Equal(1, result.PlaylistsFailed);
        Assert.Equal(0, result.PlaylistsCreated);
        Assert.Equal(2, inventory.Count);
        Assert.Empty(manual.ProviderIds);
        _libraryManagerMock.Verify(manager => manager.DeleteItem(manual, It.IsAny<DeleteOptions>()), Times.Never);
        _libraryManagerMock.Verify(manager => manager.UpdateItemAsync(manual, It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>()), Times.Never);
    }

    [Fact]
    public async Task AHostWithoutRegistrationEvidenceCannotTurnAReturnedIdIntoRollbackAuthority()
    {
        var owner = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var unproven = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = incumbent.Name };
        var inventory = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent };
        ArrangeOwnedInventory(owner, inventory, hostPopulatesEntries: false);
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns(() =>
        {
            inventory[unproven.Id] = unproven;
            return Task.FromResult(new PlaylistCreationResult(unproven.Id.ToString()));
        });
        var result = await CreateSut(emulateRegistration: false).UpdatePlaylistsForAllUsersAsync([CreateResult(owner.Id, owner.Username, 1)], TestContext.Current.CancellationToken);
        Assert.Equal(1, result.PlaylistsFailed);
        Assert.Equal(0, result.PlaylistsCreated);
        Assert.Equal(2, inventory.Count);
        Assert.Empty(unproven.ProviderIds);
        _libraryManagerMock.Verify(manager => manager.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()), Times.Never);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task LibraryAccessWithdrawnDuringDurableAdmissionCannotReachHostCreationOrDeleteTheIncumbent(bool withdraw, bool disableOwner)
    {
        var owner = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var replacement = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = incumbent.Name };
        var playlists = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent };
        ArrangeOwnedInventory(owner, playlists);
        var movie = new Movie { Id = Guid.NewGuid(), Path = "/media/current.mkv" };
        _libraryManagerMock.Setup(library => library.GetItemById(movie.Id)).Returns(movie);
        var withdrawn = false;
        _libraryManagerMock.Setup(library => library.GetItemIds(It.IsAny<InternalItemsQuery>())).Returns(() => withdrawn ? [] : [movie.Id]);
        var data = new Mock<IUserDataManager>();
        data.Setup(manager => manager.GetUserData(owner, movie)).Returns(new UserItemData { Key = "unseen", Played = false });
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns(() =>
        {
            playlists[replacement.Id] = replacement;
            return Task.FromResult(new PlaylistCreationResult(replacement.Id.ToString()));
        });
        var service = CreateSut(data.Object, write: (path, contents) =>
        {
            Jellyfin.Plugin.JellyfinHelper.Services.Common.AtomicFile.WriteAllText(path, contents);
            withdrawn = withdraw;
            owner.SetPermission(Jellyfin.Database.Implementations.Enums.PermissionKind.IsDisabled, disableOwner);
        });
        var result = await service.UpdatePlaylistsForAllUsersAsync([new RecommendationResult { UserId = owner.Id, UserName = owner.Username, Recommendations = [new() { ItemId = movie.Id, ItemType = "Movie" }] }], TestContext.Current.CancellationToken);
        var blocked = withdraw || disableOwner;
        Assert.Equal(blocked ? 0 : 1, result.PlaylistsCreated);
        _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()), blocked ? Times.Never() : Times.Once());
        Assert.Equal(disableOwner ? 1 : 0, result.PlaylistsFailed);
        if (disableOwner)
        {
            Assert.Contains(incumbent.Id, playlists.Keys);
            _libraryManagerMock.Verify(manager => manager.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()), Times.Never);
        }
        else if (withdraw)
        {
            Assert.DoesNotContain(incumbent.Id, playlists.Keys);
            _libraryManagerMock.Verify(manager => manager.DeleteItem(incumbent, It.IsAny<DeleteOptions>()), Times.Once);
        }
    }

    [Fact]
    public async Task AnUnavailableConfiguredOwnerInventoryCannotFallBackToAnUnscopedReadOrStartCreation()
    {
        var owner = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        _userManagerMock.Setup(manager => manager.GetUsers()).Returns([owner]);
        _userManagerMock.Setup(manager => manager.GetUserById(owner.Id)).Returns(owner);
        var service = CreateSut(libraryServices: new PlaylistLibraryServices(null, null) { OwnedPlaylists = _ => null! });
        Assert.Equal(1, (await service.UpdatePlaylistsForAllUsersAsync([CreateResult(owner.Id, owner.Username, 1)], TestContext.Current.CancellationToken)).PlaylistsFailed);
        _libraryManagerMock.Verify(manager => manager.GetItemList(It.Is<InternalItemsQuery>(query => !query.GroupByPresentationUniqueKey)), Times.Never);
        _libraryManagerMock.Verify(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>()), Times.Once); // Separate once-per-batch inactive-owner sweep, not an owner-inventory fallback.
        _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()), Times.Never);
    }

    [Fact]
    public async Task ARegisteredIdLessFailureAndSameNamedManualPlaylistRemainProtectedAfterServiceReconstruction()
    {
        var owner = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var partial = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = "unknown partial" };
        var manual = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = incumbent.Name };
        var replacement = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = incumbent.Name };
        var items = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent };
        ArrangeOwnedInventory(owner, items);
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns(() =>
        {
            items[partial.Id] = partial;
            return Task.FromException<PlaylistCreationResult>(new IOException("registered before ID return"));
        });
        var original = CreateSut();
        var result = CreateResult(owner.Id, owner.Username, 1);
        Assert.Equal(1, (await original.UpdatePlaylistsForAllUsersAsync([result], TestContext.Current.CancellationToken)).PlaylistsFailed);
        items[manual.Id] = manual;
        var restarted = CreateSut();
        Assert.Equal(1, (await restarted.UpdatePlaylistsForAllUsersAsync([result], TestContext.Current.CancellationToken)).PlaylistsFailed);
        _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()), Times.Once);
        _libraryManagerMock.Verify(manager => manager.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()), Times.Never);
        Assert.True(await restarted.ResolveDeferredCreationAsync(owner.Id, TestContext.Current.CancellationToken));
        Assert.Equal(manual.Id.ToString("N"), manual.ProviderIds[RecommendationPlaylistService.PreservedPlaylistProviderKey]);
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns(() =>
        {
            items[replacement.Id] = replacement;
            return Task.FromResult(new PlaylistCreationResult(replacement.Id.ToString()));
        });
        Assert.Equal(1, (await restarted.UpdatePlaylistsForAllUsersAsync([result], TestContext.Current.CancellationToken)).PlaylistsCreated);
        Assert.Contains(manual.Id, items.Keys);
        Assert.False(replacement.ProviderIds.ContainsKey(RecommendationPlaylistService.PreservedPlaylistProviderKey));
    }

    [Fact]
    public async Task APreRegistrationFailureCanReconcileAfterRestartAndContinueExplicitFullCleanup()
    {
        var owner = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var items = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent };
        ArrangeOwnedInventory(owner, items);
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).ThrowsAsync(new IOException("nothing registered"));
        Assert.Equal(1, (await CreateSut().UpdatePlaylistsForAllUsersAsync([CreateResult(owner.Id, owner.Username, 1)], TestContext.Current.CancellationToken)).PlaylistsFailed);
        Assert.Equal(1, await CreateSut().RemoveAllRecommendationPlaylistsAsync(TestContext.Current.CancellationToken));
        Assert.Empty(items);
        Assert.Empty(Directory.GetFiles(_recoveryDirectory, "*.json"));
    }

    [Fact]
    public async Task AFailedJournalCompletionPreservesTheIncumbentAndRestoresTheMarkedReplacementWithoutPreservingIt()
    {
        var owner = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var replacement = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = incumbent.Name };
        var items = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent };
        ArrangeOwnedInventory(owner, items);
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns(() =>
        {
            items[replacement.Id] = replacement;
            return Task.FromResult(new PlaylistCreationResult(replacement.Id.ToString()));
        });
        var service = CreateSut(delete: _ => throw new IOException("completion unavailable"));
        Assert.Equal(1, (await service.UpdatePlaylistsForAllUsersAsync([CreateResult(owner.Id, owner.Username, 1)], TestContext.Current.CancellationToken)).PlaylistsFailed);
        Assert.Equal(2, items.Count);
        _libraryManagerMock.Verify(manager => manager.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()), Times.Never);
        var restarted = CreateSut();
        Assert.True(await restarted.ResolveDeferredCreationAsync(owner.Id, TestContext.Current.CancellationToken));
        Assert.False(replacement.ProviderIds.ContainsKey(RecommendationPlaylistService.PreservedPlaylistProviderKey));
        Assert.Empty(Directory.GetFiles(_recoveryDirectory, "*.json"));
    }

    [Fact]
    public async Task FailedDurableMarkRestoresOnlyTheKnownUnmarkedReplacementAndCannotResolveItAsAnAmbiguousManualPlaylist()
    {
        var owner = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var replacement = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = incumbent.Name };
        var items = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent };
        ArrangeOwnedInventory(owner, items);
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns(() =>
        {
            items[replacement.Id] = replacement;
            return Task.FromResult(new PlaylistCreationResult(replacement.Id.ToString()));
        });
        var writes = 0;
        var original = CreateSut(write: (path, contents) =>
        {
            if (++writes == 3) throw new IOException("durable mark unavailable");
            Jellyfin.Plugin.JellyfinHelper.Services.Common.AtomicFile.WriteAllText(path, contents);
        });
        Assert.Equal(1, (await original.UpdatePlaylistsForAllUsersAsync([CreateResult(owner.Id, owner.Username, 1)], TestContext.Current.CancellationToken)).PlaylistsFailed);
        Assert.Equal(2, items.Count);
        var restored = CreateSut();
        Assert.False(await restored.ResolveDeferredCreationAsync(owner.Id, TestContext.Current.CancellationToken));
        Assert.False(replacement.ProviderIds.ContainsKey(RecommendationPlaylistService.PreservedPlaylistProviderKey));
        _libraryManagerMock.Verify(manager => manager.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()), Times.Never);
        Assert.Equal(2, await restored.RemoveAllRecommendationPlaylistsAsync(TestContext.Current.CancellationToken));
        Assert.Empty(items);
        Assert.Empty(Directory.GetFiles(_recoveryDirectory, "*.json"));
    }

    private sealed class LegacyPlaylistProvider : IRecommendationPlaylistService
    {
        public Task<PlaylistSyncResult> UpdatePlaylistsForAllUsersAsync(IReadOnlyList<RecommendationResult> results, CancellationToken cancellationToken = default) => Task.FromResult(new PlaylistSyncResult());

        public Task<int> RemoveAllRecommendationPlaylistsAsync(CancellationToken cancellationToken = default) => Task.FromResult(0);
    }

    public RecommendationPlaylistServiceTests()
    {
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([]);
        _playlistManagerMock.Setup(manager => manager.GetPlaylistsFolder(It.IsAny<Guid>())).Returns(new Folder { Id = Guid.NewGuid(), Path = "/data/playlists" });
        _libraryManagerMock.Setup(manager => manager.GetItemById(It.IsAny<Guid>())).Returns((Guid id) =>
        {
            var creation = _playlistManagerMock.Invocations.LastOrDefault(invocation => invocation.Method.Name == nameof(IPlaylistManager.CreatePlaylist)
                && invocation.ReturnValue is Task<PlaylistCreationResult> task && task.IsCompletedSuccessfully && Guid.TryParse(task.Result.Id, out var returned) && returned == id);
            if (creation?.Arguments[0] is not PlaylistCreationRequest request) return null;
            if (!_createdPlaylists.TryGetValue(id, out var playlist))
            {
                playlist = new MediaBrowser.Controller.Playlists.Playlist { Id = id, OwnerUserId = request.UserId, Name = request.Name, Path = "/data/playlists/created" };
                _createdPlaylists[id] = playlist;
            }

            PopulateHostedEntries(playlist);
            return playlist;
        });
        _libraryManagerMock.Setup(manager => manager.UpdateItemAsync(It.IsAny<BaseItem>(), It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
    }

    [Fact]
    public async Task AHostFailureAfterRegistrationBlocksFurtherCreatesWithoutGuessingByPlaylistName()
    {
        var user = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        _userManagerMock.Setup(manager => manager.GetUsers()).Returns([user]);
        _userManagerMock.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var old = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = user.Id, Name = RecommendationPlaylistService.BuildPlaylistName(user.Username) };
        var partial = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = user.Id, Name = "not name-based evidence" };
        var next = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = user.Id };
        var store = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [old.Id] = old };
        _playlistManagerMock.Setup(manager => manager.GetPlaylists(user.Id)).Returns(() => store.Values.ToArray());
        _libraryManagerMock.Setup(manager => manager.GetItemById(It.IsAny<Guid>())).Returns((Guid id) => store.GetValueOrDefault(id));
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(() => store.Values.Cast<BaseItem>().ToArray());
        var fail = true;
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns((PlaylistCreationRequest request) =>
        {
            if (fail) { store[partial.Id] = partial; return Task.FromException<PlaylistCreationResult>(new IOException("host entry save failed after registration")); }
            next.LinkedChildren = request.ItemIdList.Select(id => LinkedChild.Create(new Movie { Id = id })).ToArray();
            store[next.Id] = next;
            return Task.FromResult(new PlaylistCreationResult(next.Id.ToString()));
        });
        _libraryManagerMock.Setup(manager => manager.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>())).Callback<BaseItem, DeleteOptions>((item, _) => store.Remove(item.Id));
        var service = CreateSut();
        var input = CreateResult(user.Id, user.Username, 1);
        Assert.Equal(1, (await service.UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken)).PlaylistsFailed);
        Assert.Equal(1, (await service.UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken)).PlaylistsFailed);
        _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()), Times.Once);
        Assert.Equal(2, store.Count);
        _libraryManagerMock.Verify(manager => manager.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()), Times.Never);
        store.Remove(partial.Id);
        fail = false;
        Assert.Equal(1, (await service.UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken)).PlaylistsCreated);
        Assert.Equal(next.Id, Assert.Single(store.Values).Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AdministratorCanResolveAnIdLessFailureWithoutRemovingANewManualPlaylist(bool reservedName)
    {
        var user = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        _userManagerMock.Setup(manager => manager.GetUsers()).Returns([user]);
        _userManagerMock.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var old = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = user.Id, Name = RecommendationPlaylistService.BuildPlaylistName(user.Username) };
        var manual = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = user.Id, Name = reservedName ? old.Name : "manual personal playlist" };
        if (reservedName) manual.Path = Path.Join(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".m3u");
        var replacement = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = user.Id };
        var store = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [old.Id] = old };
        _playlistManagerMock.Setup(manager => manager.GetPlaylists(user.Id)).Returns(() => store.Values.ToArray());
        _libraryManagerMock.Setup(manager => manager.GetItemById(It.IsAny<Guid>())).Returns((Guid id) => store.GetValueOrDefault(id));
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(() => store.Values.Cast<BaseItem>().ToArray());
        _libraryManagerMock.Setup(manager => manager.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>())).Callback<BaseItem, DeleteOptions>((item, _) => store.Remove(item.Id));
        _libraryManagerMock.Setup(manager => manager.UpdateItemAsync(It.IsAny<BaseItem>(), It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>())).Callback<BaseItem, BaseItem, ItemUpdateType, CancellationToken>((item, _, _, _) =>
        {
            if (item.Id == manual.Id) store[manual.Id] = new MediaBrowser.Controller.Playlists.Playlist
            {
                Id = manual.Id, OwnerUserId = user.Id, Name = manual.Name, Path = manual.Path,
                ProviderIds = new Dictionary<string, string>(manual.ProviderIds)
            };
        }).Returns(Task.CompletedTask);
        var fail = true;
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns((PlaylistCreationRequest request) =>
        {
            if (fail) return Task.FromException<PlaylistCreationResult>(new IOException("host failed before registration"));
            replacement.LinkedChildren = request.ItemIdList.Select(id => LinkedChild.Create(new Movie { Id = id })).ToArray();
            store[replacement.Id] = replacement;
            return Task.FromResult(new PlaylistCreationResult(replacement.Id.ToString()));
        });
        var service = CreateSut();
        var input = CreateResult(user.Id, user.Username, 1);
        Assert.Equal(1, (await service.UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken)).PlaylistsFailed);
        store[manual.Id] = manual;
        fail = false;
        Assert.Equal(1, (await service.UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken)).PlaylistsFailed);
        Assert.True(await service.ResolveDeferredCreationAsync(user.Id, TestContext.Current.CancellationToken));
        Assert.Equal(1, (await service.UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken)).PlaylistsCreated);
        Assert.Equal(2, store.Count);
        Assert.Contains(manual.Id, store.Keys);
        Assert.Contains(replacement.Id, store.Keys);
        Assert.Equal(manual.Id.ToString("N"), manual.ProviderIds[RecommendationPlaylistService.PreservedPlaylistProviderKey]);
        _libraryManagerMock.Verify(manager => manager.UpdateItemAsync(manual, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, TestContext.Current.CancellationToken), Times.Once);
        _playlistManagerMock.Verify(manager => manager.SavePlaylistFile(manual), Times.Never());
        replacement.ProviderIds[RecommendationPlaylistService.PreservedPlaylistProviderKey] = manual.Id.ToString("N");
        // Reconstruct the registered lifecycle to prove the no-delete decision is
        // carried by durable playlist identity, not an in-process exception list.
        var restarted = CreateSut();
        await restarted.RemoveAllRecommendationPlaylistsAsync(TestContext.Current.CancellationToken);
        Assert.Equal(manual.Id, Assert.Single(store.Values).Id);
        _libraryManagerMock.Verify(manager => manager.DeleteItem(manual, It.IsAny<DeleteOptions>()), Times.Never);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("owner")]
    [InlineData("folder")]
    [InlineData("write")]
    [InlineData("read")]
    [InlineData("cancel")]
    public async Task AdministratorResolutionCannotReleaseAmbiguityBeforeDurableIdentityPreservation(string failure)
    {
        var owner = Guid.NewGuid();
        var manual = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner };
        _playlistManagerMock.Setup(manager => manager.GetPlaylists(owner)).Returns([manual]);
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([manual]);
        _libraryManagerMock.Setup(manager => manager.GetItemById(manual.Id)).Returns(manual);
        if (failure == "missing") _libraryManagerMock.Setup(manager => manager.GetItemById(manual.Id)).Returns((BaseItem?)null);
        if (failure == "owner") _libraryManagerMock.Setup(manager => manager.GetItemById(manual.Id)).Returns(new MediaBrowser.Controller.Playlists.Playlist { Id = manual.Id, OwnerUserId = Guid.NewGuid() });
        if (failure == "folder") _playlistManagerMock.Setup(manager => manager.GetPlaylistsFolder(owner)).Returns(() => null!);
        if (failure == "read") _libraryManagerMock.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Throws(new IOException("ownership unavailable"));
        if (failure is "write" or "cancel") _libraryManagerMock.Setup(manager => manager.UpdateItemAsync(It.IsAny<BaseItem>(), It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>())).ThrowsAsync(failure == "write" ? new IOException("metadata unavailable") : new OperationCanceledException());
        var service = CreateSut();
        var attempts = (System.Collections.Concurrent.ConcurrentDictionary<Guid, HashSet<Guid>>)typeof(RecommendationPlaylistService).GetField("_uncertainCreations", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(service)!;
        attempts[owner] = [];
        if (failure == "cancel") await Assert.ThrowsAsync<OperationCanceledException>(() => service.ResolveDeferredCreationAsync(owner, TestContext.Current.CancellationToken));
        else Assert.False(await service.ResolveDeferredCreationAsync(owner, TestContext.Current.CancellationToken));
        Assert.Contains(owner, attempts.Keys);
        _libraryManagerMock.Verify(manager => manager.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CreationResolutionPreservesOwnerOnlyRollbackReceiptsWithoutTreatingThemAsAttemptProof(bool sameOwner)
    {
        var owner = Guid.NewGuid();
        var playlist = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner };
        _playlistManagerMock.Setup(manager => manager.GetPlaylists(owner)).Returns([playlist]);
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([playlist]);
        _libraryManagerMock.Setup(manager => manager.GetItemById(playlist.Id)).Returns(playlist);
        var service = CreateSut();
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var attempts = (System.Collections.Concurrent.ConcurrentDictionary<Guid, HashSet<Guid>>)typeof(RecommendationPlaylistService).GetField("_uncertainCreations", flags)!.GetValue(service)!;
        var rollbacks = (System.Collections.Concurrent.ConcurrentDictionary<Guid, Guid>)typeof(RecommendationPlaylistService).GetField("_unmarkedReplacements", flags)!.GetValue(service)!;
        attempts[owner] = [];
        var receiptOwner = sameOwner ? owner : Guid.NewGuid();
        rollbacks[playlist.Id] = receiptOwner;
        Assert.True(await service.ResolveDeferredCreationAsync(owner, TestContext.Current.CancellationToken));
        Assert.Equal(receiptOwner, rollbacks[playlist.Id]);
        Assert.True(playlist.ProviderIds.ContainsKey(RecommendationPlaylistService.PreservedPlaylistProviderKey));
        _libraryManagerMock.Verify(manager => manager.UpdateItemAsync(playlist, It.IsAny<BaseItem>(), ItemUpdateType.MetadataEdit, TestContext.Current.CancellationToken), Times.Once());
        _libraryManagerMock.Verify(manager => manager.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()), Times.Never);
    }

    private void ArrangeOwnedInventory(Jellyfin.Database.Implementations.Entities.User owner, Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> items, bool hostPopulatesEntries = true)
    {
        _userManagerMock.Setup(manager => manager.GetUsers()).Returns([owner]);
        _userManagerMock.Setup(manager => manager.GetUserById(owner.Id)).Returns(owner);
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(() => items.Values.Cast<BaseItem>().ToArray());
        _libraryManagerMock.Setup(manager => manager.GetItemById(It.IsAny<Guid>())).Returns((Guid id) =>
        {
            var item = items.GetValueOrDefault(id);
            if (item is not null && hostPopulatesEntries) PopulateHostedEntries(item);
            return item;
        });
        _libraryManagerMock.Setup(manager => manager.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>())).Callback<BaseItem, DeleteOptions>((item, _) => items.Remove(item.Id));
    }

    private void PopulateHostedEntries(MediaBrowser.Controller.Playlists.Playlist playlist)
    {
        var creation = _playlistManagerMock.Invocations.LastOrDefault(invocation => invocation.Method.Name == nameof(IPlaylistManager.CreatePlaylist)
            && invocation.ReturnValue is Task<PlaylistCreationResult> task && task.IsCompletedSuccessfully && Guid.TryParse(task.Result.Id, out var returned) && returned == playlist.Id);
        if (creation?.Arguments[0] is PlaylistCreationRequest request && _populatedPlaylists.Add(playlist.Id) && playlist.LinkedChildren.Length == 0)
        {
            // Default fixtures model Jellyfin's successful AddToPlaylistInternal.
            // Omission/partial-add tests supply their actual persisted links instead.
            playlist.LinkedChildren = request.ItemIdList.Select(id => LinkedChild.Create(new Movie { Id = id })).ToArray();
        }
    }

    private void SignalHostedRegistration(MediaBrowser.Controller.Playlists.Playlist playlist, PlaylistCreationRequest request)
    {
        playlist.Name ??= request.Name;
        _registrationSignals[playlist.Id] = Interlocked.Increment(ref _registrationSequence);
        _libraryManagerMock.Raise(library => library.ItemAdded += null, _libraryManagerMock.Object, new ItemChangeEventArgs { Item = playlist });
    }

    private IPlaylistManager RegistrationAwarePlaylistManager()
    {
        var manager = new Mock<IPlaylistManager>();
        manager.Setup(value => value.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns(async (PlaylistCreationRequest request) =>
        {
            var before = Volatile.Read(ref _registrationSequence);
            var result = await _playlistManagerMock.Object.CreatePlaylist(request);
            if (Guid.TryParse(result.Id, out var id) && (!_registrationSignals.TryGetValue(id, out var signalled) || signalled <= before)
                && _libraryManagerMock.Object.GetItemById(id) is MediaBrowser.Controller.Playlists.Playlist playlist)
            {
                // The native host raises ItemAdded during registration, before its
                // CreatePlaylist task returns. Explicit race tests signal it themselves.
                SignalHostedRegistration(playlist, request);
            }

            return result;
        });
        manager.Setup(value => value.GetPlaylistsFolder(It.IsAny<Guid>())).Returns((Guid owner) => _playlistManagerMock.Object.GetPlaylistsFolder(owner));
        manager.Setup(value => value.GetPlaylistsFolder()).Returns(() => _playlistManagerMock.Object.GetPlaylistsFolder());
        manager.Setup(value => value.GetPlaylists(It.IsAny<Guid>())).Returns((Guid owner) => _playlistManagerMock.Object.GetPlaylists(owner));
        manager.Setup(value => value.SavePlaylistFile(It.IsAny<MediaBrowser.Controller.Playlists.Playlist>())).Callback<MediaBrowser.Controller.Playlists.Playlist>(playlist => _playlistManagerMock.Object.SavePlaylistFile(playlist));
        return manager.Object;
    }

    [Fact]
    public async Task AnEmptyBatchCannotDeleteAnIncumbentOrSameNamedAmbiguousRegisteredReplacement()
    {
        var owner = new Jellyfin.Database.Implementations.Entities.User("viewer", "p", "r");
        var old = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var partial = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = old.Name };
        var items = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [old.Id] = old };
        ArrangeOwnedInventory(owner, items);
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns(() => { items[partial.Id] = partial; return Task.FromException<PlaylistCreationResult>(new IOException("registered before entry save failed")); });
        var service = CreateSut();
        Assert.Equal(1, (await service.UpdatePlaylistsForAllUsersAsync([CreateResult(owner.Id, owner.Username, 1)], TestContext.Current.CancellationToken)).PlaylistsFailed);
        Assert.Equal(1, (await service.UpdatePlaylistsForAllUsersAsync([CreateResult(owner.Id, owner.Username, 0)], TestContext.Current.CancellationToken)).PlaylistsFailed);
        Assert.Equal(0, await service.RemoveAllRecommendationPlaylistsAsync(TestContext.Current.CancellationToken));
        Assert.Equal(2, items.Count);
        _libraryManagerMock.Verify(manager => manager.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()), Times.Never);
    }

    [Fact]
    public async Task FullCleanupReconcilesAnIdLessFailureWithNoNewOwnedItemInsteadOfKeepingTheIncumbentForever()
    {
        var owner = new Jellyfin.Database.Implementations.Entities.User("viewer", "p", "r");
        var old = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var items = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [old.Id] = old };
        ArrangeOwnedInventory(owner, items);
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).ThrowsAsync(new IOException("no item registered"));
        var service = CreateSut();
        Assert.Equal(1, (await service.UpdatePlaylistsForAllUsersAsync([CreateResult(owner.Id, owner.Username, 1)], TestContext.Current.CancellationToken)).PlaylistsFailed);
        Assert.Equal(1, await service.RemoveAllRecommendationPlaylistsAsync(TestContext.Current.CancellationToken));
        Assert.Empty(items);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BothMovieOriginsSurviveInitialPrerequisiteCollisionUntilFinalPlaybackDeduplication(bool prerequisiteCompletes)
    {
        var owner = new Jellyfin.Database.Implementations.Entities.User("viewer", "p", "r");
        _userManagerMock.Setup(manager => manager.GetUsers()).Returns([owner]);
        _userManagerMock.Setup(manager => manager.GetUserById(owner.Id)).Returns(owner);
        var first = new Movie { Id = Guid.NewGuid(), Path = "/media/first.mkv", ProviderIds = new() { ["Tmdb"] = "9737", ["TmdbCollection"] = "14890" } };
        var sequel = new Movie { Id = Guid.NewGuid(), Path = "/media/sequel.mkv", ProviderIds = new() { ["Tmdb"] = "8961", ["TmdbCollection"] = "14890" } };
        _libraryManagerMock.Setup(manager => manager.GetItemById(first.Id)).Returns(first);
        _libraryManagerMock.Setup(manager => manager.GetItemById(sequel.Id)).Returns(sequel);
        _libraryManagerMock.Setup(manager => manager.GetItemIds(It.IsAny<InternalItemsQuery>())).Returns([first.Id, sequel.Id]);
        var completed = false;
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) =>
        {
            if (query.User is null && query.IncludeItemTypes.Contains(BaseItemKind.Playlist)) completed = prerequisiteCompletes;
            return query.IncludeItemTypes.Contains(BaseItemKind.Movie) ? [first, sequel] : [];
        });
        var data = new Mock<IUserDataManager>();
        data.Setup(manager => manager.GetUserData(owner, It.IsAny<BaseItem>())).Returns((Jellyfin.Database.Implementations.Entities.User _, BaseItem item) => new UserItemData { Key = "sequence", Played = item.Id == first.Id && completed });
        Guid[]? delivered = null;
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Callback<PlaylistCreationRequest>(request => delivered = request.ItemIdList.ToArray()).ReturnsAsync(new PlaylistCreationResult(Guid.NewGuid().ToString()));
        var service = CreateSut(data.Object);
        await service.UpdatePlaylistsForAllUsersAsync([new RecommendationResult { UserId = owner.Id, Recommendations = [new() { ItemId = first.Id, ItemType = "Movie" }, new() { ItemId = sequel.Id, ItemType = "Movie" }] }], TestContext.Current.CancellationToken);
        Assert.Equal(prerequisiteCompletes ? sequel.Id : first.Id, Assert.Single(delivered!));
    }

    [Fact]
    public void VacantSlotBackfillSkipsPrerequisitesAlreadyVerifiedAndContinuesToDistinctPlayableCandidates()
    {
        var owner = new User("viewer", "p", "r");
        var first = new Movie { Id = Guid.NewGuid(), Path = "/media/first.mkv", InheritedParentalRatingValue = 0, ProviderIds = new() { ["Tmdb"] = "9737", ["TmdbCollection"] = "14890" } };
        var lost = new Movie { Id = Guid.NewGuid(), Path = "/media/lost.mkv", IsVirtualItem = true, InheritedParentalRatingValue = 0 };
        var later = new Movie { Id = Guid.NewGuid(), Path = "/media/distinct.mkv", InheritedParentalRatingValue = 0 };
        var copies = Enumerable.Range(0, 3).Select(index => new Movie
        {
            Id = Guid.NewGuid(), Path = "/media/sequel-copy-" + index + ".mkv", InheritedParentalRatingValue = 0,
            ProviderIds = new() { ["Tmdb"] = "8961", ["TmdbCollection"] = "14890" }
        }).ToArray();
        var movies = copies.Concat([first, lost, later]).ToDictionary(movie => movie.Id);
        _libraryManagerMock.Setup(value => value.GetItemById(It.IsAny<Guid>())).Returns((Guid id) => movies.GetValueOrDefault(id));
        _libraryManagerMock.Setup(value => value.GetItemIds(It.IsAny<InternalItemsQuery>())).Returns(movies.Keys.ToArray());
        _libraryManagerMock.Setup(value => value.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => query.IncludeItemTypes.Contains(BaseItemKind.Movie) ? movies.Values.Cast<BaseItem>().ToArray() : []);
        var playback = new Mock<IUserDataManager>();
        playback.Setup(value => value.GetUserData(owner, It.IsAny<BaseItem>())).Returns(new UserItemData { Key = "unseen", Played = false });
        static RecommendedItem Candidate(Movie movie) => new() { ItemId = movie.Id, ItemType = "Movie" };
        var publication = new RecommendationResult
        {
            UserId = owner.Id, Recommendations = [Candidate(first), Candidate(lost)],
            PlaylistCandidates = new[] { first, lost }.Concat(copies).Append(later).Select(Candidate).ToArray()
        };
        var origins = new List<(Guid Resolved, Guid Original)> { (first.Id, first.Id), (lost.Id, lost.Id) };
        var service = CreateSut(playback.Object);
        var recheck = typeof(RecommendationPlaylistService).GetMethod("RecheckPublicationDelivery", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!;
        var delivery = Assert.IsType<Guid[]>(recheck.Invoke(service, [new[] { first.Id, lost.Id }, owner, origins, publication, TestContext.Current.CancellationToken]));
        Assert.Equal(new[] { first.Id, later.Id }, delivery);
        Assert.Contains(origins, origin => origin.Resolved == later.Id && origin.Original == later.Id);
        Assert.DoesNotContain(origins, origin => copies.Any(copy => copy.Id == origin.Original));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RecoveryRelistsPlaylistsCreatedDuringMetadataPersistenceAndBoundsContinuousChanges(bool continuous)
    {
        var owner = new Jellyfin.Database.Implementations.Entities.User("viewer", "p", "r");
        var old = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var first = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = old.Name };
        var items = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [old.Id] = old };
        ArrangeOwnedInventory(owner, items);
        _playlistManagerMock.Setup(manager => manager.GetPlaylists(owner.Id)).Throws(new InvalidOperationException("viewer inventory is not ownership evidence"));
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).ThrowsAsync(new IOException("host failed before registration"));
        var service = CreateSut();
        await service.UpdatePlaylistsForAllUsersAsync([CreateResult(owner.Id, owner.Username, 1)], TestContext.Current.CancellationToken);
        items[first.Id] = first;
        var writes = 0;
        _libraryManagerMock.Setup(manager => manager.UpdateItemAsync(It.IsAny<BaseItem>(), It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>())).Returns((BaseItem _, BaseItem _, ItemUpdateType _, CancellationToken _) =>
        {
            if (++writes == 1 || continuous)
            {
                var late = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = old.Name };
                items[late.Id] = late;
            }

            return Task.CompletedTask;
        });
        Assert.Equal(!continuous, await service.ResolveDeferredCreationAsync(owner.Id, TestContext.Current.CancellationToken));
        Assert.InRange(writes, 2, 4);
        if (!continuous) Assert.All(items.Values.Where(item => item.Id != old.Id), item => Assert.Equal(item.Id.ToString("N"), item.ProviderIds[RecommendationPlaylistService.PreservedPlaylistProviderKey]));
        else Assert.Equal(1, (await service.UpdatePlaylistsForAllUsersAsync([CreateResult(owner.Id, owner.Username, 0)], TestContext.Current.CancellationToken)).PlaylistsFailed);
        _libraryManagerMock.Verify(manager => manager.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()), Times.Never);
    }

    [Fact]
    public async Task VisibilityChangesDoNotTurnAnOwnedIncumbentIntoAnUnknownCreation()
    {
        var owner = new Jellyfin.Database.Implementations.Entities.User("viewer", "p", "r");
        var old = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var replacement = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id };
        var items = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [old.Id] = old };
        ArrangeOwnedInventory(owner, items);
        var visible = false;
        _playlistManagerMock.Setup(manager => manager.GetPlaylists(owner.Id)).Returns(() => visible ? [old] : []);
        var fail = true;
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns(() =>
        {
            if (fail) return Task.FromException<PlaylistCreationResult>(new IOException("no registration"));
            items[replacement.Id] = replacement;
            return Task.FromResult(new PlaylistCreationResult(replacement.Id.ToString()));
        });
        var service = CreateSut();
        Assert.Equal(1, (await service.UpdatePlaylistsForAllUsersAsync([CreateResult(owner.Id, owner.Username, 1)], TestContext.Current.CancellationToken)).PlaylistsFailed);
        visible = true;
        fail = false;
        Assert.Equal(1, (await service.UpdatePlaylistsForAllUsersAsync([CreateResult(owner.Id, owner.Username, 1)], TestContext.Current.CancellationToken)).PlaylistsCreated);
        Assert.False(old.ProviderIds.ContainsKey(RecommendationPlaylistService.PreservedPlaylistProviderKey));
        Assert.Equal(replacement.Id, Assert.Single(items.Values).Id);
        _playlistManagerMock.Verify(manager => manager.GetPlaylists(owner.Id), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task UnratedMovieDeliveryHonorsTheOwnersExplicitJellyfinPolicy(bool blockUnrated)
    {
        var owner = new Jellyfin.Database.Implementations.Entities.User("viewer", "p", "r") { MaxParentalRatingScore = 12 };
        if (blockUnrated) owner.Preferences.Add(new Jellyfin.Database.Implementations.Entities.Preference(Jellyfin.Database.Implementations.Enums.PreferenceKind.BlockUnratedItems, "Movie"));
        var old = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var replacement = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id };
        var items = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [old.Id] = old };
        ArrangeOwnedInventory(owner, items);
        var movie = new Movie { Id = Guid.NewGuid(), Path = "/media/unrated.mkv" };
        _libraryManagerMock.Setup(manager => manager.GetItemById(movie.Id)).Returns(movie);
        _libraryManagerMock.Setup(manager => manager.GetItemIds(It.IsAny<InternalItemsQuery>())).Returns([movie.Id]);
        var data = new Mock<IUserDataManager>();
        data.Setup(manager => manager.GetUserData(owner, movie)).Returns(new UserItemData { Key = "unrated", Played = false });
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns(() => { items[replacement.Id] = replacement; return Task.FromResult(new PlaylistCreationResult(replacement.Id.ToString())); });
        var service = CreateSut(data.Object);
        var result = await service.UpdatePlaylistsForAllUsersAsync([new RecommendationResult { UserId = owner.Id, Recommendations = [new() { ItemId = movie.Id, ItemType = "Movie" }] }], TestContext.Current.CancellationToken);
        Assert.Equal(blockUnrated ? 0 : 1, result.PlaylistsCreated);
        _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()), blockUnrated ? Times.Never() : Times.Once());
    }

    [Fact]
    public async Task PlaybackStartingDuringTheOwnershipSnapshotIsCaughtBeforeHostCreation()
    {
        var owner = new Jellyfin.Database.Implementations.Entities.User("viewer", "p", "r");
        var movie = new Movie { Id = Guid.NewGuid(), Path = "/media/current.mkv" };
        var old = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        _userManagerMock.Setup(manager => manager.GetUsers()).Returns([owner]);
        _userManagerMock.Setup(manager => manager.GetUserById(owner.Id)).Returns(owner);
        _libraryManagerMock.Setup(manager => manager.GetItemById(movie.Id)).Returns(movie);
        _libraryManagerMock.Setup(manager => manager.GetItemById(old.Id)).Returns(old);
        _libraryManagerMock.Setup(manager => manager.GetItemIds(It.IsAny<InternalItemsQuery>())).Returns([movie.Id]);
        var started = false;
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => { if (!query.GroupByPresentationUniqueKey && query.IncludeItemTypes.Contains(BaseItemKind.Playlist)) started = true; return [old]; });
        var data = new Mock<IUserDataManager>();
        data.Setup(manager => manager.GetUserData(owner, movie)).Returns(() => new UserItemData { Key = "playback", Played = started });
        var service = CreateSut(data.Object);
        var result = await service.UpdatePlaylistsForAllUsersAsync([new RecommendationResult { UserId = owner.Id, Recommendations = [new() { ItemId = movie.Id, ItemType = "Movie" }] }], TestContext.Current.CancellationToken);
        Assert.True(started);
        Assert.Equal(0, result.PlaylistsFailed);
        _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FinalMovieResolutionReturnsTheOriginalSequelWhenItsPrerequisiteCompletes(bool completes)
    {
        var user = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        _userManagerMock.Setup(manager => manager.GetUsers()).Returns([user]);
        _userManagerMock.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var first = new Movie { Id = Guid.NewGuid(), Path = "/media/first.mkv", ProviderIds = new() { ["Tmdb"] = "9737", ["TmdbCollection"] = "14890" } };
        var sequel = new Movie { Id = Guid.NewGuid(), Path = "/media/sequel.mkv", ProviderIds = new() { ["Tmdb"] = "8961", ["TmdbCollection"] = "14890" } };
        _libraryManagerMock.Setup(manager => manager.GetItemById(first.Id)).Returns(first);
        _libraryManagerMock.Setup(manager => manager.GetItemById(sequel.Id)).Returns(sequel);
        _libraryManagerMock.Setup(manager => manager.GetItemIds(It.IsAny<InternalItemsQuery>())).Returns([first.Id, sequel.Id]);
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => query.IncludeItemTypes.Contains(BaseItemKind.Movie) ? [first, sequel] : []);
        var reads = 0;
        var data = new Mock<IUserDataManager>();
        data.Setup(manager => manager.GetUserData(user, It.IsAny<BaseItem>())).Returns((Jellyfin.Database.Implementations.Entities.User _, BaseItem item) => new UserItemData { Key = "playback", Played = item.Id == first.Id && ++reads > 1 && completes });
        Guid[]? delivered = null;
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Callback<PlaylistCreationRequest>(request => delivered = request.ItemIdList.ToArray()).ReturnsAsync(new PlaylistCreationResult(Guid.NewGuid().ToString()));
        var service = CreateSut(data.Object);
        var result = await service.UpdatePlaylistsForAllUsersAsync([new RecommendationResult { UserId = user.Id, Recommendations = [new() { ItemId = sequel.Id, ItemType = "Movie" }] }], TestContext.Current.CancellationToken);
        Assert.Equal(completes ? sequel.Id : first.Id, Assert.Single(delivered!));
        Assert.Equal(1, result.PlaylistsCreated);
        Assert.Equal(0, result.PlaylistsFailed);
    }

    [Theory]
    [InlineData("unseen")]
    [InlineData("completed")]
    [InlineData("engaged")]
    [InlineData("unknown")]
    [InlineData("conflicting")]
    [InlineData("unavailable")]
    [InlineData("unavailable-direct")]
    public async Task PlaylistOnlyBoxSetMembershipEnforcesOnlyAVerifiedSequenceAndDeliversTheFirstUnseenPrerequisite(string boundary)
    {
        ArgumentNullException.ThrowIfNull(boundary);
        var owner = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        var playlists = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist>();
        ArrangeOwnedInventory(owner, playlists);
        var first = new Movie { Id = Guid.NewGuid(), Path = "/media/first.mkv", ProviderIds = new() { ["Tmdb"] = "9737" } };
        var sequel = new Movie { Id = Guid.NewGuid(), Path = "/media/sequel.mkv", ProviderIds = new() { ["Tmdb"] = "8961" } };
        if (boundary == "unavailable-direct")
        {
            first.ProviderIds["TmdbCollection"] = "14890";
            sequel.ProviderIds["TmdbCollection"] = "14890";
        }

        var collection = new BoxSet { Id = Guid.NewGuid(), ProviderIds = new() { ["Tmdb"] = boundary == "unknown" ? "999999" : "14890" } };
        var conflicting = new BoxSet { Id = Guid.NewGuid(), ProviderIds = new() { ["Tmdb"] = "999998" } };
        var collections = boundary == "conflicting" ? new[] { collection, conflicting } : [collection];
        var unavailable = boundary.StartsWith("unavailable", StringComparison.Ordinal);
        var linked = new Mock<MediaBrowser.Controller.Persistence.ILinkedChildrenService>();
        linked.Setup(service => service.GetLinkedChildrenIds(It.IsAny<Guid>(), (int)MediaBrowser.Controller.Entities.LinkedChildType.Manual)).Returns([first.Id, sequel.Id]);
        _libraryManagerMock.Setup(manager => manager.GetItemById(first.Id)).Returns(first);
        _libraryManagerMock.Setup(manager => manager.GetItemById(sequel.Id)).Returns(sequel);
        _libraryManagerMock.Setup(manager => manager.GetItemIds(It.IsAny<InternalItemsQuery>())).Returns([first.Id, sequel.Id]);
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => SequenceInventory(query, first, sequel, collections, playlists, unavailable));
        var data = new Mock<IUserDataManager>();
        data.Setup(manager => manager.GetUserData(owner, It.IsAny<BaseItem>())).Returns((Jellyfin.Database.Implementations.Entities.User _, BaseItem item) => new UserItemData
        {
            Key = "sequence", Played = item.Id == first.Id && boundary == "completed", PlaybackPositionTicks = item.Id == first.Id && boundary == "engaged" ? 1 : 0
        });
        Guid[]? delivered = null;
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns((PlaylistCreationRequest request) =>
        {
            delivered = request.ItemIdList.ToArray();
            var created = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id };
            created.LinkedChildren = request.ItemIdList.Select(id => LinkedChild.Create(new Movie { Id = id })).ToArray();
            playlists[created.Id] = created;
            return Task.FromResult(new PlaylistCreationResult(created.Id.ToString()));
        });
        linked.Setup(children => children.GetLinkedChildrenIds(It.Is<Guid>(id => playlists.ContainsKey(id)), (int)MediaBrowser.Controller.Entities.LinkedChildType.Manual))
            .Returns((Guid id, int _) => playlists[id].LinkedChildren.Select(child => child.ItemId.GetValueOrDefault()).ToArray());
        var service = CreateSut(data.Object, new PlaylistLibraryServices(null, null) { LinkedChildren = linked.Object });
        var result = await service.UpdatePlaylistsForAllUsersAsync([new RecommendationResult { UserId = owner.Id, UserName = owner.Username, Recommendations = [new() { ItemId = sequel.Id, ItemType = "Movie" }] }], TestContext.Current.CancellationToken);
        Assert.Equal(boundary == "unavailable-direct", first.ProviderIds.ContainsKey("TmdbCollection"));
        Assert.Equal(boundary == "unavailable-direct", sequel.ProviderIds.ContainsKey("TmdbCollection"));
        if (boundary == "engaged")
        {
            Assert.Null(delivered);
            Assert.Equal(0, result.PlaylistsCreated);
            return;
        }

        Assert.Equal(boundary is "unseen" or "unavailable-direct" ? first.Id : sequel.Id, Assert.Single(delivered!));
        Assert.Equal(1, result.PlaylistsCreated);
        Assert.Equal(0, result.PlaylistsFailed);
    }

    private static BaseItem[] SequenceInventory(InternalItemsQuery query, Movie first, Movie sequel, BoxSet[] collections, Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> playlists, bool unavailable)
    {
        if (query.IncludeItemTypes.Contains(BaseItemKind.Movie)) return [first, sequel];
        if (query.IncludeItemTypes.Contains(BaseItemKind.BoxSet))
        {
            if (unavailable) throw new IOException("collection inventory unavailable");
            return collections;
        }

        return playlists.Values.Cast<BaseItem>().ToArray();
    }

    [Fact]
    public async Task FullRemovalCountsActualReceiptDeletionButNotAbsentOrDifferentlyOwnedIdentities()
    {
        var owner = Guid.NewGuid();
        var owned = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner };
        var foreign = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = Guid.NewGuid() };
        _userManagerMock.Setup(manager => manager.GetUsers()).Returns([]);
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([]);
        _libraryManagerMock.Setup(manager => manager.GetItemById(owned.Id)).Returns(owned);
        _libraryManagerMock.Setup(manager => manager.GetItemById(foreign.Id)).Returns(foreign);
        var journal = new PlaylistCreationJournal(_recoveryDirectory);
        var attempt = journal.Begin(owner, new HashSet<Guid>());
        journal.RecordReturned(owner, attempt.Id, owned.Id);
        owned.ProviderIds[RecommendationPlaylistService.CreationAttemptProviderKey] = attempt.Id.ToString("N");
        var service = CreateSut();
        var receipts = (System.Collections.Concurrent.ConcurrentDictionary<Guid, Guid>)typeof(RecommendationPlaylistService).GetField("_unmarkedReplacements", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(service)!;
        receipts[owned.Id] = owner;
        receipts[foreign.Id] = owner;
        receipts[Guid.NewGuid()] = owner;
        Assert.Equal(1, await service.RemoveAllRecommendationPlaylistsAsync(TestContext.Current.CancellationToken));
        _libraryManagerMock.Verify(manager => manager.DeleteItem(owned, It.IsAny<DeleteOptions>()), Times.Once);
        _libraryManagerMock.Verify(manager => manager.DeleteItem(foreign, It.IsAny<DeleteOptions>()), Times.Never);
        Assert.Empty(receipts);
    }

    [Fact]
    public async Task AReturnedIncumbentIdentityCannotBeMarkedOrRolledBackAsANewReplacement()
    {
        var user = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        _userManagerMock.Setup(manager => manager.GetUsers()).Returns([user]);
        _userManagerMock.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var old = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = user.Id, Name = RecommendationPlaylistService.BuildPlaylistName(user.Username) };
        _playlistManagerMock.Setup(manager => manager.GetPlaylists(user.Id)).Returns([old]);
        _libraryManagerMock.Setup(manager => manager.GetItemById(old.Id)).Returns(old);
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([old]);
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).ReturnsAsync(new PlaylistCreationResult(old.Id.ToString()));
        var result = await CreateSut().UpdatePlaylistsForAllUsersAsync([CreateResult(user.Id, user.Username, 1)], TestContext.Current.CancellationToken);
        Assert.Equal(1, result.PlaylistsFailed);
        Assert.Equal(0, result.PlaylistsCreated);
        Assert.Empty(old.ProviderIds);
        _libraryManagerMock.Verify(manager => manager.UpdateItemAsync(It.IsAny<BaseItem>(), It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>()), Times.Never);
        _libraryManagerMock.Verify(manager => manager.DeleteItem(old, It.IsAny<DeleteOptions>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AnUnavailableOrOversizedOwnershipSnapshotCannotStartAHostCreation(bool oversized)
    {
        var user = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        _userManagerMock.Setup(manager => manager.GetUsers()).Returns([user]);
        _userManagerMock.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var old = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = user.Id, Name = RecommendationPlaylistService.BuildPlaylistName(user.Username) };
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([old]);
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.Is<InternalItemsQuery>(query => query.User == null && query.IncludeItemTypes.Contains(BaseItemKind.Playlist)))).Returns(oversized
            ? Enumerable.Range(0, 4096).Select(_ => new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = user.Id }).Prepend(old).Cast<BaseItem>().ToArray()
            : null!);
        var result = await CreateSut().UpdatePlaylistsForAllUsersAsync([CreateResult(user.Id, user.Username, 1)], TestContext.Current.CancellationToken);
        Assert.Equal(1, result.PlaylistsFailed);
        Assert.Equal(0, result.PlaylistsCreated);
        _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()), Times.Never);
        _libraryManagerMock.Verify(manager => manager.DeleteItem(old, It.IsAny<DeleteOptions>()), Times.Never);
    }

    [Fact]
    public async Task UnavailableReconciliationAfterAnIdLessFailurePreservesBothIncumbentAndPartialCreation()
    {
        var user = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        _userManagerMock.Setup(manager => manager.GetUsers()).Returns([user]);
        _userManagerMock.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var old = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = user.Id, Name = RecommendationPlaylistService.BuildPlaylistName(user.Username) };
        var partial = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = user.Id, Name = "unknown owned creation" };
        var store = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [old.Id] = old };
        var unavailable = false;
        _playlistManagerMock.Setup(manager => manager.GetPlaylists(user.Id)).Returns(() => unavailable ? throw new IOException("ownership query unavailable") : store.Values.ToArray());
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => unavailable && query.User is null ? throw new IOException("ownership query unavailable") : store.Values.Cast<BaseItem>().ToArray());
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns(() =>
        {
            store[partial.Id] = partial;
            return Task.FromException<PlaylistCreationResult>(new IOException("host failed after registration"));
        });
        var service = CreateSut();
        var input = CreateResult(user.Id, user.Username, 1);
        Assert.Equal(1, (await service.UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken)).PlaylistsFailed);
        unavailable = true;
        Assert.Equal(1, (await service.UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken)).PlaylistsFailed);
        _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()), Times.Once);
        _libraryManagerMock.Verify(manager => manager.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()), Times.Never);
        Assert.Equal(2, store.Count);
    }

    [Fact]
    public async Task AReplacementReceiptSurvivesAnUnavailablePhysicalLookupAndBlocksAnotherCreate()
    {
        var user = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        _userManagerMock.Setup(manager => manager.GetUsers()).Returns([user]);
        _userManagerMock.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var old = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = user.Id, Name = RecommendationPlaylistService.BuildPlaylistName(user.Username) };
        var createdId = Guid.NewGuid();
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([old]);
        _libraryManagerMock.Setup(manager => manager.GetItemById(createdId)).Throws(new IOException("physical playlist lookup unavailable"));
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()))
            .Callback<PlaylistCreationRequest>(request => SignalHostedRegistration(new MediaBrowser.Controller.Playlists.Playlist { Id = createdId, OwnerUserId = user.Id, Name = request.Name }, request))
            .ReturnsAsync(new PlaylistCreationResult(createdId.ToString()));
        var service = CreateSut();
        var input = CreateResult(user.Id, user.Username, 1);
        Assert.Equal(1, (await service.UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken)).PlaylistsFailed);
        Assert.Equal(1, (await service.UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken)).PlaylistsFailed);
        _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()), Times.Once);
        _libraryManagerMock.Verify(manager => manager.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()), Times.Never);
        var receipts = (System.Collections.Concurrent.ConcurrentDictionary<Guid, Guid>)typeof(RecommendationPlaylistService).GetField("_unmarkedReplacements", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(service)!;
        var retained = Assert.Single(receipts);
        Assert.Equal(user.Id, retained.Value);
        Assert.Equal(createdId, retained.Key);
    }

    [Fact]
    public void OwnershipSnapshotsIgnoreForeignAndDuplicateRowsButRejectUnresolvedOwnedIds()
    {
        var user = Guid.NewGuid();
        var owned = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = user };
        var foreign = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = Guid.NewGuid() };
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([owned, foreign, owned]);
        var service = CreateSut();
        var ids = (HashSet<Guid>)typeof(RecommendationPlaylistService).GetMethod("GetOwnedPlaylistIds", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(service, [user])!;
        Assert.Equal(owned.Id, Assert.Single(ids));
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([owned, foreign, new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.Empty, OwnerUserId = user }]);
        var exception = Assert.Throws<System.Reflection.TargetInvocationException>(() => typeof(RecommendationPlaylistService).GetMethod("GetOwnedPlaylistIds", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.Invoke(service, [user]));
        Assert.IsType<IOException>(exception.InnerException);
        _libraryManagerMock.Verify(manager => manager.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()), Times.Never);
    }

    [Fact]
    public async Task ADirectoryWhoseNameEndsInM3uKeepsItsDurablyMarkedReplacementWithoutAFileSave()
    {
        var user = new Jellyfin.Database.Implementations.Entities.User("viewer.m3u", "test", "test");
        _userManagerMock.Setup(manager => manager.GetUsers()).Returns([user]);
        _userManagerMock.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var directory = Path.Join(Path.GetTempPath(), "playlist-" + Guid.NewGuid().ToString("N") + ".m3u");
        Directory.CreateDirectory(directory);
        try
        {
            var created = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = user.Id, Path = directory };
            Assert.False(created.IsFile);
            _libraryManagerMock.Setup(manager => manager.GetItemById(created.Id)).Returns(created);
            _libraryManagerMock.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([]);
            _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()))
                .Callback<PlaylistCreationRequest>(request => created.LinkedChildren = request.ItemIdList.Select(id => LinkedChild.Create(new Movie { Id = id })).ToArray())
                .ReturnsAsync(new PlaylistCreationResult(created.Id.ToString()));
            _playlistManagerMock.Setup(manager => manager.SavePlaylistFile(created)).Throws(new IOException("a directory is not an M3U file"));
            var result = await CreateSut().UpdatePlaylistsForAllUsersAsync([CreateResult(user.Id, user.Username, 1)], TestContext.Current.CancellationToken);
            Assert.Equal(1, result.PlaylistsCreated);
            Assert.Equal(0, result.PlaylistsFailed);
            _playlistManagerMock.Verify(manager => manager.SavePlaylistFile(created), Times.Never);
            _libraryManagerMock.Verify(manager => manager.DeleteItem(created, It.IsAny<DeleteOptions>()), Times.Never);
            Assert.Equal(user.Id.ToString("N"), created.ProviderIds[RecommendationPlaylistService.ManagedOwnerProviderKey]);
        }
        finally { Directory.Delete(directory); }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FinalEpisodeRecheckKeepsItsSlotOrResolvesTheNextEligibleEpisodeFromTheSameSeries(bool started)
    {
        var user = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        _userManagerMock.Setup(manager => manager.GetUsers()).Returns([user]);
        _userManagerMock.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var series = new Series { Id = Guid.NewGuid(), Path = "/media/show" };
        var first = new Episode { Id = Guid.NewGuid(), SeriesId = series.Id, Path = "/media/show/1.mkv", ParentIndexNumber = 1, IndexNumber = 1 };
        var next = new Episode { Id = Guid.NewGuid(), SeriesId = series.Id, Path = "/media/show/2.mkv", ParentIndexNumber = 1, IndexNumber = 2 };
        foreach (var item in new BaseItem[] { series, first, next }) _libraryManagerMock.Setup(manager => manager.GetItemById(item.Id)).Returns(item);
        _libraryManagerMock.Setup(manager => manager.GetItemIds(It.IsAny<InternalItemsQuery>())).Returns([series.Id, first.Id, next.Id]);
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => query.IncludeItemTypes.Contains(BaseItemKind.Episode) ? [first, next] : []);
        var reads = 0;
        var data = new Mock<IUserDataManager>();
        data.Setup(manager => manager.GetUserData(user, It.IsAny<BaseItem>())).Returns((Jellyfin.Database.Implementations.Entities.User _, BaseItem item) => new UserItemData { Key = "playback", PlaybackPositionTicks = item.Id == first.Id && ++reads > 1 && started ? 1 : 0 });
        Guid[]? delivered = null;
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Callback<PlaylistCreationRequest>(request => delivered = request.ItemIdList.ToArray()).ReturnsAsync(new PlaylistCreationResult(Guid.NewGuid().ToString()));
        var service = CreateSut(data.Object);
        var result = await service.UpdatePlaylistsForAllUsersAsync([new RecommendationResult { UserId = user.Id, Recommendations = [new() { ItemId = series.Id, ItemType = "Series" }] }], TestContext.Current.CancellationToken);
        Assert.Equal(started ? next.Id : first.Id, Assert.Single(delivered!));
        Assert.Equal(1, result.PlaylistsCreated);
        Assert.Equal(0, result.PlaylistsFailed);
    }

    [Fact]
    public async Task ReenabledOwnerKeepsTheirRenamedManagedPlaylistDuringTheStaleDisabledSweep()
    {
        var enabled = new Jellyfin.Database.Implementations.Entities.User("enabled", "test", "test");
        var disabled = new Jellyfin.Database.Implementations.Entities.User("disabled", "test", "test");
        disabled.SetPermission(Jellyfin.Database.Implementations.Enums.PermissionKind.IsDisabled, true);
        _userManagerMock.Setup(manager => manager.GetUsers()).Returns([enabled, disabled]);
        _userManagerMock.Setup(manager => manager.GetUserById(enabled.Id)).Returns(enabled);
        _userManagerMock.Setup(manager => manager.GetUserById(disabled.Id)).Returns(disabled);
        var renamed = new MediaBrowser.Controller.Playlists.Playlist
        {
            Id = Guid.NewGuid(), OwnerUserId = disabled.Id, Name = "Earlier managed name",
            ProviderIds = new() { [RecommendationPlaylistService.ManagedOwnerProviderKey] = disabled.Id.ToString("N") }
        };
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) =>
        {
            if (query.User == enabled) disabled.SetPermission(Jellyfin.Database.Implementations.Enums.PermissionKind.IsDisabled, false);
            return query.User == enabled ? [] : [renamed];
        });
        var result = await CreateSut().UpdatePlaylistsForAllUsersAsync([new RecommendationResult { UserId = enabled.Id }], TestContext.Current.CancellationToken);
        Assert.Equal(0, result.OldPlaylistsRemoved);
        Assert.Equal(0, result.PlaylistsFailed);
        _libraryManagerMock.Verify(manager => manager.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()), Times.Never);
    }

    [Theory]
    [InlineData("update")]
    [InlineData("parent")]
    [InlineData("file")]
    public async Task FailedReplacementMarkerPreservesTheIncumbentAndRollsBackOnlyTheNewOwnedPlaylist(string failure)
    {
        var user = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        _userManagerMock.Setup(manager => manager.GetUsers()).Returns([user]);
        _userManagerMock.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var old = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = user.Id, Name = RecommendationPlaylistService.BuildPlaylistName(user.Username) };
        var created = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = user.Id, Path = failure == "file" ? "/data/playlists/new.m3u" : "/data/playlists/new" };
        _libraryManagerMock.Setup(manager => manager.GetItemById(created.Id)).Returns(created);
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([old]);
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).ReturnsAsync(new PlaylistCreationResult(created.Id.ToString()));
        if (failure == "parent") _playlistManagerMock.Setup(manager => manager.GetPlaylistsFolder(user.Id)).Returns((Folder)null!);
        if (failure == "update") _libraryManagerMock.Setup(manager => manager.UpdateItemAsync(created, It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("marker update failed"));
        if (failure == "file") _playlistManagerMock.Setup(manager => manager.SavePlaylistFile(created)).Throws(new IOException("playlist file failed"));
        var result = await CreateSut().UpdatePlaylistsForAllUsersAsync([CreateResult(user.Id, user.Username, 1)], TestContext.Current.CancellationToken);
        Assert.Equal(0, result.PlaylistsCreated);
        Assert.Equal(1, result.PlaylistsFailed);
        _libraryManagerMock.Verify(manager => manager.DeleteItem(old, It.IsAny<DeleteOptions>()), Times.Never);
        _libraryManagerMock.Verify(manager => manager.DeleteItem(created, It.IsAny<DeleteOptions>()), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ConfirmedEmptyFinalRecheckRemovesStalePlaylistButUnavailableRecheckPreservesIt(bool unavailable)
    {
        var user = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        _userManagerMock.Setup(manager => manager.GetUsers()).Returns([user]);
        _userManagerMock.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var movie = new Movie { Id = Guid.NewGuid(), Path = "/media/movie.mkv" };
        var old = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = user.Id, Name = RecommendationPlaylistService.BuildPlaylistName(user.Username) };
        var removed = false;
        _libraryManagerMock.Setup(manager => manager.GetItemById(movie.Id)).Returns(movie);
        _libraryManagerMock.Setup(manager => manager.GetItemIds(It.IsAny<InternalItemsQuery>())).Returns([movie.Id]);
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(() => removed ? [] : [old]);
        _libraryManagerMock.Setup(manager => manager.DeleteItem(old, It.IsAny<DeleteOptions>())).Callback(() => removed = true);
        var reads = 0;
        var data = new Mock<IUserDataManager>();
        data.Setup(manager => manager.GetUserData(user, movie)).Returns(() =>
        {
            reads++;
            if (reads == 2 && unavailable) throw new IOException("final playback state unavailable");
            return new UserItemData { Key = "playback", PlaybackPositionTicks = reads == 1 ? 0 : 1 };
        });
        var service = CreateSut(data.Object);
        var result = await service.UpdatePlaylistsForAllUsersAsync([new RecommendationResult { UserId = user.Id, Recommendations = [new() { ItemId = movie.Id, ItemType = "Movie" }] }], TestContext.Current.CancellationToken);
        Assert.Equal(!unavailable, removed);
        Assert.Equal(unavailable ? 1 : 0, result.PlaylistsFailed);
        Assert.Equal(unavailable ? 0 : 1, result.OldPlaylistsRemoved);
        _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()), Times.Never);
    }

    [Fact]
    public async Task FailedMarkerAndRollbackKeepOneReceiptAndBlockAnotherReplacementUntilRecovery()
    {
        var user = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        _userManagerMock.Setup(manager => manager.GetUsers()).Returns([user]);
        _userManagerMock.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var old = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = user.Id, Name = RecommendationPlaylistService.BuildPlaylistName(user.Username) };
        var replacement = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = user.Id };
        var retryReplacement = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = user.Id };
        var store = new Dictionary<Guid, BaseItem> { [old.Id] = old };
        _libraryManagerMock.Setup(manager => manager.GetItemById(It.IsAny<Guid>())).Returns((Guid id) => store.GetValueOrDefault(id));
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(() => store.Values.ToArray());
        _playlistManagerMock.Setup(manager => manager.GetPlaylists(user.Id)).Returns(() => store.Values.OfType<MediaBrowser.Controller.Playlists.Playlist>().ToArray());
        var creates = 0;
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns((PlaylistCreationRequest request) =>
        {
            var item = ++creates == 1 ? replacement : retryReplacement;
            if (creates > 1) Assert.False(store.ContainsKey(replacement.Id));
            item.LinkedChildren = request.ItemIdList.Select(id => LinkedChild.Create(new Movie { Id = id })).ToArray();
            store[item.Id] = item;
            return Task.FromResult(new PlaylistCreationResult(item.Id.ToString()));
        });
        var fail = true;
        _libraryManagerMock.Setup(manager => manager.UpdateItemAsync(replacement, It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>())).Returns(() => fail ? Task.FromException(new IOException("marker unavailable")) : Task.CompletedTask);
        _libraryManagerMock.Setup(manager => manager.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>())).Callback<BaseItem, DeleteOptions>((item, _) =>
        {
            if (item.Id == replacement.Id && fail) throw new IOException("rollback unavailable");
            store.Remove(item.Id);
        });
        var service = CreateSut();
        var input = CreateResult(user.Id, user.Username, 1);
        Assert.Equal(1, (await service.UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken)).PlaylistsFailed);
        Assert.Equal(1, (await service.UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken)).PlaylistsFailed);
        _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()), Times.Once);
        _libraryManagerMock.Verify(manager => manager.DeleteItem(old, It.IsAny<DeleteOptions>()), Times.Never);
        fail = false;
        Assert.Equal(1, (await service.UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken)).PlaylistsCreated);
        _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()), Times.Exactly(2));
        _libraryManagerMock.Verify(manager => manager.DeleteItem(old, It.IsAny<DeleteOptions>()), Times.Once);
        Assert.Equal(retryReplacement.Id, Assert.Single(store.Values).Id);
    }

    [Theory]
    [InlineData("artifacts", true)]
    [InlineData("mixed", false)]
    [InlineData("changed", false)]
    [InlineData("changed-before-return", false)]
    public async Task FailedMarkerRollbackUsesVerifiedReceiptWithoutDeletingMixedOrChangedLocations(string location, bool deleteFiles)
    {
        var owner = new User("viewer", "test", "test");
        var root = Path.Join(_recoveryDirectory, "native-playlists");
        var path = Path.Join(root, "replacement");
        Directory.CreateDirectory(path);
        await File.WriteAllTextAsync(Path.Join(path, "playlist.xml"), "playlist artifact", TestContext.Current.CancellationToken);
        if (location == "mixed") await File.WriteAllTextAsync(Path.Join(path, "movie.mkv"), "retained media", TestContext.Current.CancellationToken);
        _playlistManagerMock.Setup(manager => manager.GetPlaylistsFolder(owner.Id)).Returns(new Folder { Path = root });
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var replacement = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Path = path };
        var items = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent };
        ArrangeOwnedInventory(owner, items);
        _libraryManagerMock.Setup(manager => manager.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>())).Callback<BaseItem, DeleteOptions>((item, options) =>
        {
            if (options.DeleteFileLocation) Directory.Delete(item.Path, recursive: true);
            items.Remove(item.Id);
        });
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns((PlaylistCreationRequest request) =>
        {
            replacement.LinkedChildren = request.ItemIdList.Select(id => LinkedChild.Create(new Movie { Id = id })).ToArray();
            items[replacement.Id] = replacement;
            SignalHostedRegistration(replacement, request);
            if (location == "changed-before-return")
            {
                replacement.Path = Path.Join(root, "changed");
                Directory.CreateDirectory(replacement.Path);
                File.WriteAllText(Path.Join(replacement.Path, "playlist.xml"), "unrelated artifact");
            }

            return Task.FromResult(new PlaylistCreationResult(replacement.Id.ToString()));
        });
        _libraryManagerMock.Setup(manager => manager.UpdateItemAsync(replacement, It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>())).Returns(() =>
        {
            if (location == "changed")
            {
                replacement.Path = Path.Join(root, "changed");
                Directory.CreateDirectory(replacement.Path);
                File.WriteAllText(Path.Join(replacement.Path, "playlist.xml"), "unrelated artifact");
            }

            return Task.FromException(new IOException("marker persistence failed"));
        });
        var service = CreateSut();
        var result = await service.UpdatePlaylistsForAllUsersAsync([CreateResult(owner.Id, owner.Username, 1)], TestContext.Current.CancellationToken);
        Assert.Equal(1, result.PlaylistsFailed);
        Assert.True(items.ContainsKey(incumbent.Id));
        Assert.Equal(!deleteFiles, items.ContainsKey(replacement.Id));
        Assert.Equal(deleteFiles ? 1 : 2, items.Count);
        Assert.Empty(replacement.ProviderIds);
        if (deleteFiles)
        {
            _libraryManagerMock.Verify(manager => manager.DeleteItem(replacement, It.Is<DeleteOptions>(options => options.DeleteFileLocation)), Times.Once);
        }
        else
        {
            _libraryManagerMock.Verify(manager => manager.DeleteItem(replacement, It.IsAny<DeleteOptions>()), Times.Never);
            var receipts = Assert.IsType<System.Collections.Concurrent.ConcurrentDictionary<Guid, Guid>>(typeof(RecommendationPlaylistService).GetField("_unmarkedReplacements", System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.GetValue(service));
            Assert.Equal(owner.Id, receipts[replacement.Id]);
            Assert.Equal(replacement.Id, new PlaylistCreationJournal(_recoveryDirectory).Get(owner.Id)!.ReturnedId);
        }
        _libraryManagerMock.Verify(manager => manager.DeleteItem(incumbent, It.IsAny<DeleteOptions>()), Times.Never);
        Assert.Equal(!deleteFiles, File.Exists(Path.Join(path, "playlist.xml")));
        if (location == "mixed") Assert.True(File.Exists(Path.Join(path, "movie.mkv")));
        if (location is "changed" or "changed-before-return") Assert.True(File.Exists(Path.Join(replacement.Path, "playlist.xml")));
    }

    [Fact]
    public async Task UnmarkedRollbackKeepsItsReceiptAfterDatabaseFallbackUntilTheCapturedNativeDefinitionIsGone()
    {
        var owner = new User("viewer", "test", "test");
        var root = Path.Join(_recoveryDirectory, "native");
        var path = Path.Join(root, "replacement");
        Directory.CreateDirectory(path);
        await File.WriteAllTextAsync(Path.Join(path, "playlist.xml"), "original definition", TestContext.Current.CancellationToken);
        _playlistManagerMock.Setup(manager => manager.GetPlaylistsFolder(owner.Id)).Returns(new Folder { Path = root });
        var incumbent = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Name = RecommendationPlaylistService.BuildPlaylistName(owner.Username) };
        var replacement = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id, Path = path };
        var retry = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = owner.Id };
        var items = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist> { [incumbent.Id] = incumbent };
        ArrangeOwnedInventory(owner, items);
        var creates = 0;
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns((PlaylistCreationRequest request) =>
        {
            var item = ++creates == 1 ? replacement : retry;
            item.LinkedChildren = request.ItemIdList.Select(id => LinkedChild.Create(new Movie { Id = id })).ToArray();
            items[item.Id] = item;
            return Task.FromResult(new PlaylistCreationResult(item.Id.ToString()));
        });
        _libraryManagerMock.Setup(manager => manager.UpdateItemAsync(replacement, It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>())).ThrowsAsync(new IOException("mark failed"));
        _libraryManagerMock.Setup(manager => manager.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>())).Callback<BaseItem, DeleteOptions>((item, options) =>
        {
            if (item.Id == replacement.Id && options.DeleteFileLocation)
            {
                File.WriteAllText(Path.Join(path, "foreign.mkv"), "retained media");
                throw new IOException("native delete failed before DB fallback");
            }

            items.Remove(item.Id);
        });
        var service = CreateSut();
        var input = CreateResult(owner.Id, owner.Username, 1);
        Assert.Equal(1, (await service.UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken)).PlaylistsFailed);
        Assert.False(items.ContainsKey(replacement.Id));
        var flags = System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic;
        var receipts = Assert.IsType<System.Collections.Concurrent.ConcurrentDictionary<Guid, Guid>>(typeof(RecommendationPlaylistService).GetField("_unmarkedReplacements", flags)!.GetValue(service));
        var proofs = Assert.IsType<System.Collections.IDictionary>(typeof(RecommendationPlaylistService).GetField("_creationProofs", flags)!.GetValue(service), exactMatch: false);
        Assert.Equal(owner.Id, receipts[replacement.Id]);
        Assert.True(proofs.Contains(replacement.Id));
        var original = await File.ReadAllTextAsync(Path.Join(_recoveryDirectory, owner.Id.ToString("N") + ".json"), TestContext.Current.CancellationToken);
        Assert.Equal(1, (await service.UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken)).PlaylistsFailed);
        Assert.False(await service.ResolveDeferredCreationAsync(owner.Id, TestContext.Current.CancellationToken));
        Assert.Equal(1, creates);
        Assert.Equal(owner.Id, receipts[replacement.Id]);
        Assert.True(proofs.Contains(replacement.Id));
        Assert.Equal(original, await File.ReadAllTextAsync(Path.Join(_recoveryDirectory, owner.Id.ToString("N") + ".json"), TestContext.Current.CancellationToken));
        Assert.Equal(incumbent.Id, Assert.Single(items).Key);
        Assert.Equal("retained media", await File.ReadAllTextAsync(Path.Join(path, "foreign.mkv"), TestContext.Current.CancellationToken));
        File.Delete(Path.Join(path, "foreign.mkv"));
        File.Delete(Path.Join(path, "playlist.xml"));
        Directory.Delete(path);
        Assert.Equal(1, (await service.UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken)).PlaylistsCreated);
        Assert.Equal(2, creates);
        Assert.False(receipts.ContainsKey(replacement.Id));
        Assert.False(proofs.Contains(replacement.Id));
        Assert.Equal(retry.Id, Assert.Single(items).Key);
        _libraryManagerMock.Verify(manager => manager.DeleteItem(replacement, It.Is<DeleteOptions>(options => options.DeleteFileLocation)), Times.Once);
        _libraryManagerMock.Verify(manager => manager.DeleteItem(replacement, It.Is<DeleteOptions>(options => !options.DeleteFileLocation)), Times.Once);
        Assert.Empty(new PlaylistCreationJournal(_recoveryDirectory).Pending());
    }

    [Fact]
    public async Task CancellationDuringMarkingRollsBackOnlyTheReturnedReplacementAndPreservesTheIncumbent()
    {
        var user = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        _userManagerMock.Setup(manager => manager.GetUsers()).Returns([user]);
        _userManagerMock.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var old = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = user.Id, Name = RecommendationPlaylistService.BuildPlaylistName(user.Username) };
        var replacement = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = user.Id };
        _libraryManagerMock.Setup(manager => manager.GetItemById(replacement.Id)).Returns(replacement);
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([old]);
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()))
            .Callback<PlaylistCreationRequest>(request => replacement.LinkedChildren = request.ItemIdList.Select(id => LinkedChild.Create(new Movie { Id = id })).ToArray())
            .ReturnsAsync(new PlaylistCreationResult(replacement.Id.ToString()));
        _libraryManagerMock.Setup(manager => manager.UpdateItemAsync(replacement, It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>())).ThrowsAsync(new OperationCanceledException());
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateSut().UpdatePlaylistsForAllUsersAsync([CreateResult(user.Id, user.Username, 1)], TestContext.Current.CancellationToken));
        _libraryManagerMock.Verify(manager => manager.DeleteItem(replacement, It.IsAny<DeleteOptions>()), Times.Once);
        _libraryManagerMock.Verify(manager => manager.DeleteItem(old, It.IsAny<DeleteOptions>()), Times.Never);
    }

    [Fact]
    public async Task RealHostTagInitializationFiltersTheFirstEpisodeBeforeOrderingAndKeepsTheNextEligibleEpisode()
    {
        var user = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        user.Preferences.Add(new Jellyfin.Database.Implementations.Entities.Preference(Jellyfin.Database.Implementations.Enums.PreferenceKind.BlockedTags, "blocked"));
        _userManagerMock.Setup(manager => manager.GetUsers()).Returns([user]);
        _userManagerMock.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var series = new Series { Id = Guid.NewGuid(), Path = "/media/show", InheritedParentalRatingValue = 6 };
        var blocked = new Episode { Id = Guid.NewGuid(), SeriesId = series.Id, Path = "/media/show/1.mkv", ParentIndexNumber = 1, IndexNumber = 1, Tags = ["blocked"], InheritedParentalRatingValue = 6 };
        var allowed = new Episode { Id = Guid.NewGuid(), SeriesId = series.Id, Path = "/media/show/2.mkv", ParentIndexNumber = 1, IndexNumber = 2, InheritedParentalRatingValue = 6 };
        _libraryManagerMock.Setup(manager => manager.GetItemById(series.Id)).Returns(series);
        _libraryManagerMock.Setup(manager => manager.GetItemById(allowed.Id)).Returns(allowed);
        _libraryManagerMock.Setup(manager => manager.GetItemIds(It.IsAny<InternalItemsQuery>())).Returns([series.Id, allowed.Id]);
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => query.IncludeItemTypes.Contains(BaseItemKind.Episode)
            ? new[] { blocked, allowed }.Where(episode => !query.ExcludeInheritedTags.Intersect(episode.Tags).Any()).Cast<BaseItem>().ToArray()
            : []);
        var data = new Mock<IUserDataManager>();
        data.Setup(manager => manager.GetUserData(user, It.IsAny<BaseItem>())).Returns(new UserItemData { Key = "unseen" });
        Guid[]? delivered = null;
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Callback<PlaylistCreationRequest>(request => delivered = request.ItemIdList.ToArray()).ReturnsAsync(new PlaylistCreationResult(Guid.NewGuid().ToString()));
        var service = CreateSut(data.Object);
        var result = await service.UpdatePlaylistsForAllUsersAsync([new RecommendationResult { UserId = user.Id, Recommendations = [new() { ItemId = series.Id, ItemType = "Series" }] }], TestContext.Current.CancellationToken);
        Assert.Equal(allowed.Id, Assert.Single(delivered!));
        Assert.Equal(1, result.PlaylistsCreated);
        Assert.Equal(0, result.PlaylistsFailed);
        _libraryManagerMock.Verify(manager => manager.GetItemList(It.Is<InternalItemsQuery>(query => query.IncludeItemTypes.Contains(BaseItemKind.Episode) && query.ExcludeInheritedTags.Contains("blocked"))), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ASequelCannotKeepCompletionEvidenceFromALibraryExcludedBeforeFinalDelivery(bool excludePredecessor)
    {
        var user = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        _userManagerMock.Setup(manager => manager.GetUsers()).Returns([user]);
        _userManagerMock.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var first = new Movie { Id = Guid.NewGuid(), Path = "/media/excluded/first.mkv", ProviderIds = new() { ["Tmdb"] = "9737", ["TmdbCollection"] = "14890" } };
        var sequel = new Movie { Id = Guid.NewGuid(), Path = "/media/sequel.mkv", ProviderIds = new() { ["Tmdb"] = "8961", ["TmdbCollection"] = "14890" } };
        var other = new Movie { Id = Guid.NewGuid(), Path = "/media/other.mkv" };
        var config = new PluginConfiguration();
        var configuration = new Mock<IPluginConfigurationService>();
        configuration.Setup(value => value.GetConfiguration()).Returns(config);
        _libraryManagerMock.Setup(manager => manager.GetVirtualFolders()).Returns(
        [
            new MediaBrowser.Model.Entities.VirtualFolderInfo { Name = "Allowed", Locations = ["/media"] },
            new MediaBrowser.Model.Entities.VirtualFolderInfo { Name = "Excluded", Locations = ["/media/excluded"] }
        ]);
        foreach (var item in new[] { first, sequel, other }) _libraryManagerMock.Setup(manager => manager.GetItemById(item.Id)).Returns(item);
        _libraryManagerMock.Setup(manager => manager.GetItemIds(It.IsAny<InternalItemsQuery>())).Returns([first.Id, sequel.Id, other.Id]);
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => query.IncludeItemTypes.Contains(BaseItemKind.Movie) ? [first, sequel, other] : []);
        var data = new Mock<IUserDataManager>();
        data.Setup(manager => manager.GetUserData(user, It.IsAny<BaseItem>())).Returns((Jellyfin.Database.Implementations.Entities.User _, BaseItem item) =>
        {
            if (item.Id == first.Id && excludePredecessor) config.ExcludedLibraries = "Excluded";
            return new UserItemData { Key = "played", Played = item.Id == first.Id };
        });
        Guid[]? delivered = null;
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Callback<PlaylistCreationRequest>(request => delivered = request.ItemIdList.ToArray()).ReturnsAsync(new PlaylistCreationResult(Guid.NewGuid().ToString()));
        var service = CreateSut(data.Object, new PlaylistLibraryServices(configuration.Object, null));
        var result = await service.UpdatePlaylistsForAllUsersAsync([new RecommendationResult { UserId = user.Id, Recommendations = [new() { ItemId = sequel.Id, ItemType = "Movie" }, new() { ItemId = other.Id, ItemType = "Movie" }] }], TestContext.Current.CancellationToken);
        Assert.Equal(excludePredecessor ? new[] { other.Id } : [sequel.Id, other.Id], delivered);
        Assert.Equal(0, result.PlaylistsFailed);
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(5, false)]
    [InlineData(8, false)]
    [InlineData(0, true)]
    [InlineData(double.NaN, true)]
    [InlineData(10, false)]
    public async Task AnExplicitOpinionArrivingAfterResolutionIsRecheckedWithoutInventingPlayback(double rating, bool eligible)
    {
        var user = new Jellyfin.Database.Implementations.Entities.User("viewer", "p", "r") { Id = Guid.NewGuid() };
        _userManagerMock.Setup(manager => manager.GetUsers()).Returns([user]);
        _userManagerMock.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var movie = new Movie { Id = Guid.NewGuid(), Path = "/media/movie.mkv" };
        _libraryManagerMock.Setup(manager => manager.GetItemIds(It.IsAny<InternalItemsQuery>())).Returns([movie.Id]);
        _libraryManagerMock.Setup(manager => manager.GetItemById(movie.Id)).Returns(movie);
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([]);
        var reads = 0;
        var data = new Mock<IUserDataManager>();
        data.Setup(manager => manager.GetUserData(user, movie)).Returns(() => new UserItemData
        {
            Key = "opinion-only", Rating = ++reads == 1 ? null : rating, Played = false, PlayCount = 0, PlaybackPositionTicks = 0
        });
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).ReturnsAsync(new PlaylistCreationResult(Guid.NewGuid().ToString()));
        var service = CreateSut(data.Object);
        var saved = new RecommendationResult { UserId = user.Id, Recommendations = [new RecommendedItem { ItemId = movie.Id, ItemType = "Movie" }] };
        var result = await service.UpdatePlaylistsForAllUsersAsync([saved], TestContext.Current.CancellationToken);
        Assert.Equal(eligible ? 1 : 0, result.PlaylistsCreated);
        Assert.Equal(0, result.PlaylistsFailed);
        Assert.Equal(eligible ? 3 : 2, reads); // Successful creation also rechecks after durable admission.
        Assert.Equal(movie.Id, Assert.Single(saved.Recommendations).ItemId);
        _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()), eligible ? Times.Once : Times.Never);
    }

    [Fact]
    public async Task ALocallyRatedUnplayedPredecessorCannotBeDeliveredAsIfItWereUnseen()
    {
        var user = new Jellyfin.Database.Implementations.Entities.User("viewer", "p", "r") { Id = Guid.NewGuid() };
        _userManagerMock.Setup(manager => manager.GetUsers()).Returns([user]);
        _userManagerMock.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var first = new Movie { Id = Guid.NewGuid(), Path = "/media/first.mkv", ProviderIds = new() { ["Tmdb"] = "9737", ["TmdbCollection"] = "14890" } };
        var sequel = new Movie { Id = Guid.NewGuid(), Path = "/media/sequel.mkv", ProviderIds = new() { ["Tmdb"] = "8961", ["TmdbCollection"] = "14890" } };
        var other = new Movie { Id = Guid.NewGuid(), Path = "/media/other.mkv" };
        foreach (var movie in new[] { first, sequel, other }) _libraryManagerMock.Setup(manager => manager.GetItemById(movie.Id)).Returns(movie);
        _libraryManagerMock.Setup(manager => manager.GetItemIds(It.IsAny<InternalItemsQuery>())).Returns([first.Id, sequel.Id, other.Id]);
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => query.IncludeItemTypes.Contains(BaseItemKind.Movie) ? [first, sequel, other] : []);
        var data = new Mock<IUserDataManager>();
        data.Setup(manager => manager.GetUserData(user, It.IsAny<BaseItem>())).Returns((Jellyfin.Database.Implementations.Entities.User _, BaseItem item) => new UserItemData
        {
            Key = item.Id.ToString(), Rating = item.Id == first.Id ? 2 : null
        });
        Guid[]? delivered = null;
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Callback<PlaylistCreationRequest>(request => delivered = request.ItemIdList.ToArray()).ReturnsAsync(new PlaylistCreationResult(Guid.NewGuid().ToString()));
        var service = CreateSut(data.Object);
        await service.UpdatePlaylistsForAllUsersAsync([new RecommendationResult { UserId = user.Id, Recommendations = [new() { ItemId = sequel.Id, ItemType = "Movie" }, new() { ItemId = other.Id, ItemType = "Movie" }] }], TestContext.Current.CancellationToken);
        Assert.Equal(new[] { other.Id }, delivered);
    }

    [Fact]
    public async Task AParentalRestrictionChangedDuringResolutionIsAuthoritativeAtPlaylistCreation()
    {
        var userId = Guid.NewGuid();
        var initial = new Jellyfin.Database.Implementations.Entities.User("viewer", "p", "r") { Id = userId, MaxParentalRatingScore = 18 };
        var restricted = new Jellyfin.Database.Implementations.Entities.User("viewer", "p", "r") { Id = userId, MaxParentalRatingScore = 6 };
        var resolved = false;
        _userManagerMock.Setup(manager => manager.GetUsers()).Returns([initial]);
        _userManagerMock.Setup(manager => manager.GetUserById(userId)).Returns(() => resolved ? restricted : initial);
        var movie = new Movie { Id = Guid.NewGuid(), Path = "/media/restricted.mkv", InheritedParentalRatingValue = 18 };
        _libraryManagerMock.Setup(manager => manager.GetItemIds(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => query.User == restricted ? [] : [movie.Id]);
        _libraryManagerMock.Setup(manager => manager.GetItemById(movie.Id)).Returns(() => { resolved = true; return movie; });
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([]);
        var data = new Mock<IUserDataManager>();
        data.Setup(manager => manager.GetUserData(It.IsAny<Jellyfin.Database.Implementations.Entities.User>(), movie)).Returns(new UserItemData { Key = "unseen" });
        var service = CreateSut(data.Object);
        await service.UpdatePlaylistsForAllUsersAsync([new RecommendationResult { UserId = userId, Recommendations = [new() { ItemId = movie.Id, ItemType = "Movie" }] }], TestContext.Current.CancellationToken);
        _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()), Times.Never);
        _libraryManagerMock.Verify(manager => manager.ConfigureUserAccess(It.IsAny<InternalItemsQuery>(), restricted), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OwnerDisabledOrDeletedDuringMediaResolutionReceivesNoNewPlaylist(bool deleted)
    {
        var user = new Jellyfin.Database.Implementations.Entities.User("viewer", "p", "r") { Id = Guid.NewGuid() };
        var resolved = false;
        _userManagerMock.Setup(manager => manager.GetUsers()).Returns([user]);
        _userManagerMock.Setup(manager => manager.GetUserById(user.Id)).Returns(() => resolved && deleted ? null : user);
        var movie = new Movie { Id = Guid.NewGuid(), Path = "/media/movie.mkv" };
        _libraryManagerMock.Setup(manager => manager.GetItemIds(It.IsAny<InternalItemsQuery>())).Returns([movie.Id]);
        _libraryManagerMock.Setup(manager => manager.GetItemById(movie.Id)).Returns(() =>
        {
            resolved = true;
            if (!deleted) user.SetPermission(Jellyfin.Database.Implementations.Enums.PermissionKind.IsDisabled, true);
            return movie;
        });
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([]);
        var data = new Mock<IUserDataManager>();
        data.Setup(manager => manager.GetUserData(user, movie)).Returns(new UserItemData { Key = "unseen" });
        var service = CreateSut(data.Object);
        await service.UpdatePlaylistsForAllUsersAsync([new RecommendationResult { UserId = user.Id, Recommendations = [new() { ItemId = movie.Id, ItemType = "Movie" }] }], TestContext.Current.CancellationToken);
        _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()), Times.Never);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task CachedSequelDeliveryResolvesAnAuthorizedUnseenPredecessorWithoutAnExtraSlot(bool firstCompleted, bool firstPartial)
    {
        var user = new Jellyfin.Database.Implementations.Entities.User("viewer", "p", "r") { Id = Guid.NewGuid() };
        _userManagerMock.Setup(manager => manager.GetUsers()).Returns([user]);
        _userManagerMock.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var first = new Movie { Id = Guid.NewGuid(), Path = "/media/first.mkv", ProviderIds = new() { ["Tmdb"] = "9737", ["TmdbCollection"] = "14890" } };
        var second = new Movie { Id = Guid.NewGuid(), Path = "/media/second.mkv", ProviderIds = new() { ["Tmdb"] = "8961", ["TmdbCollection"] = "14890" } };
        var other = new Movie { Id = Guid.NewGuid(), Path = "/media/other.mkv" };
        _libraryManagerMock.Setup(manager => manager.GetItemIds(It.IsAny<InternalItemsQuery>())).Returns([first.Id, second.Id, other.Id]);
        foreach (var movie in new[] { first, second, other }) _libraryManagerMock.Setup(manager => manager.GetItemById(movie.Id)).Returns(movie);
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => query.IncludeItemTypes.Contains(BaseItemKind.Movie) && query.User == user ? [first, second, other] : []);
        var data = new Mock<IUserDataManager>();
        data.Setup(manager => manager.GetUserData(user, It.IsAny<BaseItem>())).Returns((Jellyfin.Database.Implementations.Entities.User _, BaseItem item) => new UserItemData
        {
            Key = item.Id.ToString(), Played = item.Id == first.Id && firstCompleted, PlaybackPositionTicks = item.Id == first.Id && firstPartial ? 800 : 0
        });
        Guid[]? delivered = null;
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Callback<PlaylistCreationRequest>(request => delivered = request.ItemIdList.ToArray()).ReturnsAsync(new PlaylistCreationResult(Guid.NewGuid().ToString()));
        var service = CreateSut(data.Object);
        var input = new RecommendationResult { UserId = user.Id, Recommendations = [new() { ItemId = second.Id, ItemType = "Movie", TmdbId = 8961 }, new() { ItemId = other.Id, ItemType = "Movie" }] };
        await service.UpdatePlaylistsForAllUsersAsync([input], TestContext.Current.CancellationToken);
        var nextPart = firstCompleted ? second.Id : first.Id;
        Guid[] expected = firstPartial ? [other.Id] : [nextPart, other.Id];
        Assert.Equal(expected, delivered);
        Assert.Equal(second.Id, input.Recommendations[0].ItemId);
        _libraryManagerMock.Verify(manager => manager.ConfigureUserAccess(It.Is<InternalItemsQuery>(query => query.IncludeItemTypes.Contains(BaseItemKind.Movie)), user), firstPartial ? Times.Once() : Times.Exactly(3));
    }

    [Theory]
    [InlineData(300, false, 0)]
    [InlineData(800, false, 0)]
    [InlineData(0, true, 0)]
    [InlineData(0, false, 1)]
    public async Task AWatchStartedAfterRankingMustNotReappearInANewPlaylist(long position, bool completed, int playCount)
    {
        var user = new Jellyfin.Database.Implementations.Entities.User("viewer", "p", "r") { Id = Guid.NewGuid() };
        _userManagerMock.Setup(manager => manager.GetUsers()).Returns([user]);
        _userManagerMock.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var movie = new Movie { Id = Guid.NewGuid(), Path = "/media/movie.mkv", RunTimeTicks = 1000 };
        _libraryManagerMock.Setup(manager => manager.GetItemIds(It.IsAny<InternalItemsQuery>())).Returns([movie.Id]);
        _libraryManagerMock.Setup(manager => manager.GetItemById(movie.Id)).Returns(movie);
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([]);
        var data = new Mock<IUserDataManager>();
        data.Setup(manager => manager.GetUserData(user, movie)).Returns(new UserItemData { Key = "progress", Played = completed, PlaybackPositionTicks = position, PlayCount = playCount });
        var service = CreateSut(data.Object);
        await service.UpdatePlaylistsForAllUsersAsync([new RecommendationResult { UserId = user.Id, Recommendations = [new() { ItemId = movie.Id, ItemType = "Movie" }] }], TestContext.Current.CancellationToken);
        _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()), Times.Never);
    }

    [Fact]
    public async Task PlaylistDeliveryUsesOnlyTheUserVisibleCopyOfTheSameProviderTitle()
    {
        var user = new Jellyfin.Database.Implementations.Entities.User("viewer", "p", "r") { Id = Guid.NewGuid() };
        _userManagerMock.Setup(manager => manager.GetUsers()).Returns([user]);
        _userManagerMock.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var visible = new Movie { Id = Guid.NewGuid(), Path = "/media/visible/movie.mkv", ProviderIds = new() { ["Tmdb"] = "900" } };
        var hidden = Guid.NewGuid();
        var accessPredicates = new List<Guid[]>();
        _libraryManagerMock.Setup(manager => manager.ConfigureUserAccess(It.IsAny<InternalItemsQuery>(), user))
            .Callback<InternalItemsQuery, Jellyfin.Database.Implementations.Entities.User>((query, _) => accessPredicates.Add(query.ItemIds.ToArray()));
        _libraryManagerMock.Setup(manager => manager.GetItemIds(It.IsAny<InternalItemsQuery>())).Returns([visible.Id]);
        _libraryManagerMock.Setup(manager => manager.GetItemById(visible.Id)).Returns(visible);
        _libraryManagerMock.Setup(manager => manager.GetItemById(hidden)).Throws(new InvalidOperationException("A hidden library copy must not be resolved."));
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([]);
        var data = new Mock<IUserDataManager>();
        data.Setup(manager => manager.GetUserData(user, visible)).Returns(new UserItemData { Key = "unseen", Played = false });
        Guid[]? delivered = null;
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Callback<PlaylistCreationRequest>(request => delivered = request.ItemIdList.ToArray()).ReturnsAsync(new PlaylistCreationResult(Guid.NewGuid().ToString()));
        var service = CreateSut(data.Object);
        await service.UpdatePlaylistsForAllUsersAsync([new RecommendationResult { UserId = user.Id, UserName = user.Username, Recommendations = [new() { ItemId = hidden, ItemType = "Movie", TmdbId = 900 }, new() { ItemId = visible.Id, ItemType = "Movie", TmdbId = 900 }] }], TestContext.Current.CancellationToken);
        Assert.Equal(new[] { visible.Id }, delivered);
        _libraryManagerMock.Verify(manager => manager.GetItemById(hidden), Times.Never);
        Assert.NotEmpty(accessPredicates);
        Assert.All(accessPredicates, predicate => Assert.Empty(predicate));
    }

    [Fact]
    public async Task CreatedPrivatePlaylistKeepsOwnerProvenanceAndIsCleanedAfterAccountDeletion()
    {
        var user = new Jellyfin.Database.Implementations.Entities.User("Alice", "default", "default") { Id = Guid.NewGuid() };
        var other = new Jellyfin.Database.Implementations.Entities.User("Bob", "default", "default") { Id = Guid.NewGuid() };
        var deleted = false;
        _userManagerMock.Setup(manager => manager.GetUsers()).Returns(() => deleted ? new[] { other } : [user, other]);
        _userManagerMock.Setup(manager => manager.GetUserById(user.Id)).Returns(() => deleted ? null : user);
        _userManagerMock.Setup(manager => manager.GetUserById(other.Id)).Returns(other);
        var stored = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist>();
        _libraryManagerMock.Setup(manager => manager.GetItemById(It.IsAny<Guid>())).Returns((Guid id) => stored.GetValueOrDefault(id));
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) =>
            stored.Values.Where(playlist => query.User is null || playlist.OwnerUserId == query.User.Id).Cast<BaseItem>().ToArray());
        _libraryManagerMock.Setup(manager => manager.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>())).Callback<BaseItem, DeleteOptions>((item, _) => stored.Remove(item.Id));
        _libraryManagerMock.Setup(manager => manager.UpdateItemAsync(It.IsAny<BaseItem>(), It.IsAny<BaseItem>(), It.IsAny<ItemUpdateType>(), It.IsAny<CancellationToken>())).Returns(Task.CompletedTask);
        _playlistManagerMock.Setup(manager => manager.GetPlaylistsFolder(user.Id)).Returns(new Folder { Id = Guid.NewGuid(), Path = "/data/playlists" });
        PlaylistCreationRequest? captured = null;
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).ReturnsAsync((PlaylistCreationRequest request) =>
        {
            captured = request;
            var playlist = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = request.UserId, Name = request.Name, Path = "/data/playlists/managed" };
            playlist.LinkedChildren = request.ItemIdList.Select(id => LinkedChild.Create(new Movie { Id = id })).ToArray();
            stored.Add(playlist.Id, playlist);
            return new PlaylistCreationResult(playlist.Id.ToString());
        });
        var service = CreateSut();
        Assert.Equal(1, (await service.UpdatePlaylistsForAllUsersAsync([CreateResult(user.Id, user.Username, 1)], TestContext.Current.CancellationToken)).PlaylistsCreated);
        var created = Assert.Single(stored.Values);
        Assert.Equal(user.Id, captured!.UserId);
        Assert.False(captured.Public);
        Assert.Empty(captured.Users);
        Assert.Equal(user.Id.ToString("N"), created.ProviderIds[RecommendationPlaylistService.ManagedOwnerProviderKey]);
        _playlistManagerMock.Verify(manager => manager.SavePlaylistFile(created), Times.Never);
        var manual = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = user.Id, Name = RecommendationPlaylistService.BuildPlaylistName(user.Username) + "_Backup" };
        var otherOwned = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = other.Id, Name = RecommendationPlaylistService.BuildPlaylistName(other.Username), ProviderIds = new() { [RecommendationPlaylistService.ManagedOwnerProviderKey] = other.Id.ToString("N") } };
        stored.Add(manual.Id, manual);
        stored.Add(otherOwned.Id, otherOwned);
        deleted = true;
        var cleanup = await service.UpdatePlaylistsForAllUsersAsync([], TestContext.Current.CancellationToken);
        Assert.Equal(1, cleanup.OldPlaylistsRemoved);
        Assert.DoesNotContain(created.Id, stored.Keys);
        Assert.Contains(manual.Id, stored.Keys);
        Assert.Contains(otherOwned.Id, stored.Keys);
        _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()), Times.Once);
    }

    [Theory]
    [InlineData(true, false, 1)]
    [InlineData(false, false, 0)]
    [InlineData(true, true, 0)]
    public async Task InactiveOwnerSweepNeedsACompleteRosterAndVerifiedOwnership(bool rosterAvailable, bool ownerUnavailable, int expectedRemoved)
    {
        var user = new Jellyfin.Database.Implementations.Entities.User("Disabled", "default", "default") { Id = Guid.NewGuid() };
        user.SetPermission(Jellyfin.Database.Implementations.Enums.PermissionKind.IsDisabled, true);
        _userManagerMock.Setup(manager => manager.GetUsers()).Returns(rosterAvailable ? new[] { user } : null!);
        if (ownerUnavailable) _userManagerMock.Setup(manager => manager.GetUserById(user.Id)).Throws(new IOException("test owner unavailable"));
        else _userManagerMock.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var playlist = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = user.Id, Name = "Earlier managed name", ProviderIds = new() { [RecommendationPlaylistService.ManagedOwnerProviderKey] = user.Id.ToString("N") } };
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => query.User is null ? [playlist] : []);
        var result = await CreateSut().UpdatePlaylistsForAllUsersAsync([], TestContext.Current.CancellationToken);
        Assert.Equal(expectedRemoved, result.OldPlaylistsRemoved);
        _libraryManagerMock.Verify(manager => manager.DeleteItem(playlist, It.IsAny<DeleteOptions>()), Times.Exactly(expectedRemoved));
        _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()), Times.Never);
    }

    [Fact]
    public async Task AVisiblePlaylistWithAnotherOwnerIsPreservedEvenWhenItsNameMatches()
    {
        var user = Guid.NewGuid();
        SetupUserManagerSingleUser(user, "Alice");
        var other = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = Guid.NewGuid(), Name = RecommendationPlaylistService.BuildPlaylistName("Alice") };
        SetupPlaylistLookup([other]);
        Assert.Equal(0, await CreateSut().RemoveAllRecommendationPlaylistsAsync(TestContext.Current.CancellationToken));
        _libraryManagerMock.Verify(manager => manager.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()), Times.Never);
    }

    [Fact]
    public async Task CancellationDuringDatabaseOnlyPlaylistCleanupIsPropagated()
    {
        var user = Guid.NewGuid();
        SetupUserManagerSingleUser(user, "Alice");
        var playlist = BuildFakePlaylist(RecommendationPlaylistService.BuildPlaylistName("Alice"));
        SetupPlaylistLookup([playlist]);
        _libraryManagerMock.Setup(manager => manager.DeleteItem(playlist, It.IsAny<DeleteOptions>())).Callback<BaseItem, DeleteOptions>((_, options) =>
        {
            if (options.DeleteFileLocation) throw new IOException("test file-location failure");
            throw new OperationCanceledException("test cancelled fallback");
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => CreateSut().RemoveAllRecommendationPlaylistsAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task FinalPlaylistResolutionRechecksCurrentLibraryScopeWatchedEpisodesVirtualStubsAndParentalPolicy()
    {
        var user = new Jellyfin.Database.Implementations.Entities.User("viewer", "default", "default") { Id = Guid.NewGuid(), MaxParentalRatingScore = 12 };
        _userManagerMock.Setup(manager => manager.GetUsers()).Returns([user]);
        _userManagerMock.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var series = new Series { Id = Guid.NewGuid(), Path = "/media/show", InheritedParentalRatingValue = 6 };
        Episode Episode(int index, string? path = null, bool virtualItem = false, int rating = 6) => new()
        {
            Id = Guid.NewGuid(), SeriesId = series.Id, ParentIndexNumber = 1, IndexNumber = index,
            Path = path ?? $"/media/show/{index}.mkv", IsVirtualItem = virtualItem, InheritedParentalRatingValue = rating
        };
        var watched = Episode(1);
        var excluded = Episode(2, "/media/excluded/episode.mkv");
        var flagged = Episode(3, virtualItem: true);
        var restricted = Episode(4, rating: 18);
        var pluginStub = Episode(5, "/data/plugins/JellyNext/virtual/episode.mkv");
        var permitted = Episode(6);
        var watchedMovie = new Movie { Id = Guid.NewGuid(), Path = "/media/watched.mkv", InheritedParentalRatingValue = 6 };
        var excludedMovie = new Movie { Id = Guid.NewGuid(), Path = "/media/excluded/movie.mkv", InheritedParentalRatingValue = 6 };
        var allowedMovie = new Movie { Id = Guid.NewGuid(), Path = "/media/allowed.mkv", InheritedParentalRatingValue = 6 };
        var result = new RecommendationResult
        {
            UserId = user.Id, UserName = user.Username,
            Recommendations = [new() { ItemId = watchedMovie.Id, ItemType = "Movie" }, new() { ItemId = excludedMovie.Id, ItemType = "Movie" }, new() { ItemId = series.Id, ItemType = "Series" }, new() { ItemId = allowedMovie.Id, ItemType = "Movie" }]
        };
        foreach (var item in new BaseItem[] { series, watchedMovie, excludedMovie, allowedMovie }) _libraryManagerMock.Setup(manager => manager.GetItemById(item.Id)).Returns(item);
        _libraryManagerMock.Setup(manager => manager.GetItemIds(It.IsAny<InternalItemsQuery>())).Returns([series.Id, watchedMovie.Id, excludedMovie.Id, allowedMovie.Id, permitted.Id]);
        _libraryManagerMock.Setup(manager => manager.GetItemById(permitted.Id)).Returns(permitted);
        _libraryManagerMock.Setup(manager => manager.GetVirtualFolders()).Returns(
        [
            new MediaBrowser.Model.Entities.VirtualFolderInfo { Name = "Allowed", Locations = ["/media", "/data"] },
            new MediaBrowser.Model.Entities.VirtualFolderInfo { Name = "Excluded", Locations = ["/media/excluded"] }
        ]);
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => query.IncludeItemTypes.Contains(BaseItemKind.Episode) ? [watched, excluded, flagged, restricted, pluginStub, permitted] : []);
        var data = new Mock<IUserDataManager>();
        data.Setup(manager => manager.GetUserData(user, It.IsAny<BaseItem>())).Returns((Jellyfin.Database.Implementations.Entities.User _, BaseItem item) => new UserItemData { Key = item.Id.ToString(), Played = item.Id == watched.Id || item.Id == watchedMovie.Id });
        var config = new Mock<IPluginConfigurationService>();
        config.Setup(value => value.GetConfiguration()).Returns(new PluginConfiguration { ExcludedLibraries = "Excluded" });
        Guid[]? delivered = null;
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Callback<PlaylistCreationRequest>(request => delivered = request.ItemIdList.ToArray()).ReturnsAsync(new PlaylistCreationResult(Guid.NewGuid().ToString()));
        var service = CreateSut(data.Object,
            new PlaylistLibraryServices(config.Object, Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures.TestMockFactory.CreateVirtualItemDetector()));
        var synced = await service.UpdatePlaylistsForAllUsersAsync([result], TestContext.Current.CancellationToken);
        Assert.Equal(1, synced.PlaylistsCreated);
        Assert.Equal(new[] { permitted.Id, allowedMovie.Id }, delivered);
        _libraryManagerMock.Verify(manager => manager.GetItemList(It.Is<InternalItemsQuery>(query => query.IncludeItemTypes.Contains(BaseItemKind.Episode) && query.User == user)), Times.Once);
        Assert.Equal(4, result.Recommendations.Count);
    }

    private RecommendationPlaylistService CreateSut(IUserDataManager? data = null, PlaylistLibraryServices? libraryServices = null, Action<string, string>? write = null, Action<string>? delete = null, long journalBudget = PlaylistCreationJournal.MaximumJournalBytes, bool emulateRegistration = true, Func<PlaylistCreationJournal.Attempt[], PlaylistCreationJournal.Attempt[]>? read = null) =>
        new(
            emulateRegistration ? RegistrationAwarePlaylistManager() : _playlistManagerMock.Object,
            _userManagerMock.Object,
            _libraryManagerMock.Object,
            _pluginLogMock.Object,
            _loggerMock.Object,
            data,
            libraryServices)
        {
            RecoveryDirectory = _recoveryDirectory,
            WriteCreationState = write ?? ((path, contents) => Jellyfin.Plugin.JellyfinHelper.Services.Common.AtomicFile.WriteAllText(path, contents)),
            DeleteCreationState = delete ?? File.Delete,
            ReadCreationInventory = read ?? (static inventory => inventory),
            CreationJournalByteBudget = journalBudget
        };

    private static RecommendationResult CreateResult(Guid userId, string userName, int itemCount)
    {
        var items = new Collection<RecommendedItem>();
        for (var i = 0; i < itemCount; i++)
        {
            items.Add(new RecommendedItem
            {
                ItemId = Guid.NewGuid(),
                Name = $"Item {i}",
                ItemType = "Movie",
                Score = 1.0 - (i * 0.05)
            });
        }

        return new RecommendationResult
        {
            UserId = userId,
            UserName = userName,
            Recommendations = items
        };
    }

    /// <summary>
    ///     Convenience wrapper: sets up the playlist-lookup query to return an empty list. Equivalent to SetupPlaylistLookup(Array.Empty&lt;BaseItem&gt;()).
    /// </summary>
    private void SetupPlaylistQuery() => SetupPlaylistLookup(Array.Empty<BaseItem>());

    private void SetupEpisodeResolution(Dictionary<Guid, Guid>? seriesEpisodeMap = null)
    {
        _libraryManagerMock
            .Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q =>
                q.IncludeItemTypes != null &&
                q.IncludeItemTypes.Length == 1 &&
                q.IncludeItemTypes[0] == BaseItemKind.Episode)))
            .Returns<InternalItemsQuery>(query =>
            {
                if (query.AncestorIds is { Length: > 0 })
                {
                    var seriesId = query.AncestorIds[0];
                    if (seriesEpisodeMap != null && seriesEpisodeMap.TryGetValue(seriesId, out var episodeId))
                    {
                        return new List<BaseItem> { new MediaBrowser.Controller.Entities.TV.Episode { Id = episodeId, Path = "/media/ep.mkv" } };
                    }

                    return new List<BaseItem> { new MediaBrowser.Controller.Entities.TV.Episode { Id = Guid.NewGuid(), Path = "/media/ep.mkv" } };
                }

                return new List<BaseItem>();
            });
    }

    [Fact]
    public async Task UpdatePlaylists_CreatesPlaylistForEachUser()
    {
        var user1 = Guid.NewGuid();
        var user2 = Guid.NewGuid();
        var results = new List<RecommendationResult>
        {
            CreateResult(user1, "Alice", 5),
            CreateResult(user2, "Bob", 3)
        };

        SetupEnabledUsers(results);
        SetupPlaylistQuery();
        _playlistManagerMock.Setup(m => m.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()))
            .ReturnsAsync(() => new PlaylistCreationResult(Guid.NewGuid().ToString()));

        var sut = CreateSut();
        var syncResult = await sut.UpdatePlaylistsForAllUsersAsync(results, CancellationToken.None);

        Assert.Equal(2, syncResult.PlaylistsCreated);
        Assert.Equal(8, syncResult.TotalItemsAdded);
        Assert.Equal(0, syncResult.PlaylistsFailed);
    }

    [Fact]
    public async Task UpdatePlaylists_CreatesPrivatePlaylistsPerUser()
    {
        var userId = Guid.NewGuid();
        var results = new List<RecommendationResult> { CreateResult(userId, "Alice", 3) };
        SetupEnabledUsers(results);

        PlaylistCreationRequest? captured = null;
        SetupPlaylistQuery();
        _playlistManagerMock.Setup(m => m.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()))
            .Callback<PlaylistCreationRequest>(req => captured = req)
            .ReturnsAsync(new PlaylistCreationResult(Guid.NewGuid().ToString()));

        var sut = CreateSut();
        await sut.UpdatePlaylistsForAllUsersAsync(results, CancellationToken.None);

        Assert.NotNull(captured);
        Assert.Equal(userId, captured.UserId);
        Assert.Equal(false, captured.Public);
        Assert.NotNull(captured.Users);
        Assert.Empty(captured.Users);
    }

    [Fact]
    public async Task UpdatePlaylists_SkipsUsersWithNoRecommendations()
    {
        var results = new List<RecommendationResult>
        {
            CreateResult(Guid.NewGuid(), "Alice", 0)
        };

        SetupEnabledUsers(results);
        SetupPlaylistQuery();
        var sut = CreateSut();
        var syncResult = await sut.UpdatePlaylistsForAllUsersAsync(results, CancellationToken.None);

        Assert.Equal(0, syncResult.PlaylistsCreated);
        Assert.Equal(0, syncResult.TotalItemsAdded);
        _playlistManagerMock.Verify(
            m => m.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()), Times.Never);
    }

    [Fact]
    [Trait("Category", "Performance")]
    public async Task UpdatePlaylists_100Users20Items_CompletesWithin5Seconds()
    {
        var results = new List<RecommendationResult>(100);
        var users = new List<Jellyfin.Database.Implementations.Entities.User>(100);
        for (var i = 0; i < 100; i++)
        {
            var userId = Guid.NewGuid();
            results.Add(CreateResult(userId, $"User{i}", 20));

            // The SUT verifies each user before building a playlist and skips any it cannot resolve,
            // so the full roster must be configured or every user is skipped and nothing is created.
            var user = new Jellyfin.Database.Implementations.Entities.User($"User{i}", "default", "default") { Id = userId };
            users.Add(user);
            _userManagerMock.Setup(m => m.GetUserById(userId)).Returns(user);
        }

        _userManagerMock.Setup(m => m.GetUsers()).Returns(users);

        SetupPlaylistQuery();
        _playlistManagerMock.Setup(m => m.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()))
            .ReturnsAsync(() => new PlaylistCreationResult(Guid.NewGuid().ToString()));

        var sut = CreateSut();
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var syncResult = await sut.UpdatePlaylistsForAllUsersAsync(results, CancellationToken.None);
        sw.Stop();

        Assert.Equal(100, syncResult.PlaylistsCreated);
        Assert.Equal(2000, syncResult.TotalItemsAdded);
        if (Environment.GetEnvironmentVariable("RUN_PERF_ASSERTS") == "1")
        {
            Assert.True(sw.ElapsedMilliseconds < 5000, "Sync took too long: " + sw.ElapsedMilliseconds + "ms");
        }
    }

    [Fact]
    public async Task UpdatePlaylists_HandlesCreationFailureGracefully()
    {
        var results = new List<RecommendationResult>
        {
            CreateResult(Guid.NewGuid(), "Alice", 5)
        };

        SetupEnabledUsers(results);
        SetupPlaylistQuery();
        _playlistManagerMock.Setup(m => m.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()))
            .ThrowsAsync(new InvalidOperationException("Playlist creation failed"));

        var sut = CreateSut();
        var syncResult = await sut.UpdatePlaylistsForAllUsersAsync(results, CancellationToken.None);

        Assert.Equal(0, syncResult.PlaylistsCreated);
        Assert.Equal(1, syncResult.PlaylistsFailed);
    }

    [Fact]
    public async Task UpdatePlaylists_CancellationRespected()
    {
        var results = new List<RecommendationResult>
        {
            CreateResult(Guid.NewGuid(), "Alice", 5)
        };
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var sut = CreateSut();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            sut.UpdatePlaylistsForAllUsersAsync(results, cts.Token));
    }

    [Fact]
    public async Task UpdatePlaylists_EmptyResultsList_Succeeds()
    {
        var results = new List<RecommendationResult>();
        var sut = CreateSut();
        var syncResult = await sut.UpdatePlaylistsForAllUsersAsync(results, CancellationToken.None);

        Assert.Equal(0, syncResult.PlaylistsCreated);
        Assert.Equal(0, syncResult.TotalItemsAdded);
        Assert.Equal(0, syncResult.PlaylistsFailed);
    }

    [Fact]
    public void BuildPlaylistName_ContainsPrefixAndUserName()
    {
        var name = RecommendationPlaylistService.BuildPlaylistName("Alice");

        Assert.StartsWith(RecommendationPlaylistService.PlaylistNamePrefix, name);
        Assert.Contains("for Alice", name);
    }

    [Fact]
    public void BuildPlaylistName_FallsBackToYou_WhenNameEmpty()
    {
        var name = RecommendationPlaylistService.BuildPlaylistName("");

        Assert.StartsWith(RecommendationPlaylistService.PlaylistNamePrefix, name);
        Assert.Contains("for you", name);
    }

    [Fact]
    public async Task UpdatePlaylists_NullResults_ThrowsArgumentNull()
    {
        var sut = CreateSut();

        await Assert.ThrowsAsync<ArgumentNullException>(() =>
            sut.UpdatePlaylistsForAllUsersAsync(null!, CancellationToken.None));
    }

    [Fact]
    public async Task UpdatePlaylists_PreservesEngineOrder()
    {
        var userId = Guid.NewGuid();
        // Verify that the service preserves the engine's diversity-reranked order (no re-sort by score)
        var result = new RecommendationResult
        {
            UserId = userId,
            UserName = "Alice",
            Recommendations = new Collection<RecommendedItem>
            {
                new() { ItemId = Guid.NewGuid(), Name = "Low",  ItemType = "Movie", Score = 0.30 },
                new() { ItemId = Guid.NewGuid(), Name = "High", ItemType = "Movie", Score = 0.95 },
                new() { ItemId = Guid.NewGuid(), Name = "Mid",  ItemType = "Movie", Score = 0.60 }
            }
        };
        var results = new List<RecommendationResult> { result };
        SetupEnabledUsers(results);

        SetupPlaylistQuery();

        IReadOnlyList<Guid>? capturedItemIds = null;
        _playlistManagerMock.Setup(m => m.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()))
            .Callback<PlaylistCreationRequest>(req => capturedItemIds = req.ItemIdList)
            .ReturnsAsync(new PlaylistCreationResult(Guid.NewGuid().ToString()));

        var sut = CreateSut();
        await sut.UpdatePlaylistsForAllUsersAsync(results, CancellationToken.None);

        Assert.NotNull(capturedItemIds);
        var expectedIds = result.Recommendations
            .Select(r => r.ItemId)
            .ToArray();
        Assert.Equal(expectedIds, capturedItemIds);
    }

    [Fact]
    public void ResolvePlaylistItemIds_MoviesPassedThrough()
    {
        var sut = CreateSut();
        var movieId = Guid.NewGuid();
        var recs = new Collection<RecommendedItem>
        {
            new() { ItemId = movieId, Name = "Test Movie", ItemType = "Movie", Score = 0.9 }
        };

        var result = sut.ResolvePlaylistItemIds(recs, 100);

        var resultItem = Assert.Single(result);
        Assert.Equal(movieId, resultItem);
    }

    [Fact]
    public void ResolvePlaylistItemIds_SeriesResolvedToFirstEpisode()
    {
        var seriesId = Guid.NewGuid();
        var episodeId = Guid.NewGuid();
        SetupEpisodeResolution(new Dictionary<Guid, Guid> { { seriesId, episodeId } });

        var sut = CreateSut();
        var recs = new Collection<RecommendedItem>
        {
            new() { ItemId = seriesId, Name = "Breaking Bad", ItemType = "Series", Score = 0.95 }
        };

        var result = sut.ResolvePlaylistItemIds(recs, 100);

        var resultItem = Assert.Single(result);
        Assert.Equal(episodeId, resultItem);
    }

    [Fact]
    public void ResolvePlaylistItemIds_SeriesWithNoEpisodes_Skipped()
    {
        _libraryManagerMock
            .Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q =>
                q.IncludeItemTypes != null &&
                q.IncludeItemTypes.Length == 1 &&
                q.IncludeItemTypes[0] == BaseItemKind.Episode)))
            .Returns(new List<BaseItem>());

        var sut = CreateSut();
        var recs = new Collection<RecommendedItem>
        {
            new() { ItemId = Guid.NewGuid(), Name = "Empty Series", ItemType = "Series", Score = 0.9 }
        };

        var result = sut.ResolvePlaylistItemIds(recs, 100);

        Assert.Empty(result);
    }

    [Fact]
    public void ResolvePlaylistItemIds_MixedContent_CorrectlyResolved()
    {
        var movieId = Guid.NewGuid();
        var seriesId = Guid.NewGuid();
        var episodeId = Guid.NewGuid();
        SetupEpisodeResolution(new Dictionary<Guid, Guid> { { seriesId, episodeId } });

        var sut = CreateSut();
        var recs = new Collection<RecommendedItem>
        {
            new() { ItemId = movieId, Name = "Inception", ItemType = "Movie", Score = 0.95 },
            new() { ItemId = seriesId, Name = "Breaking Bad", ItemType = "Series", Score = 0.90 }
        };

        var result = sut.ResolvePlaylistItemIds(recs, 100);

        Assert.Equal(2, result.Length);
        Assert.Equal(movieId, result[0]);
        Assert.Equal(episodeId, result[1]);
    }

    [Fact]
    public void ResolvePlaylistItemIds_MultipleSeriesEachResolvedOnce()
    {
        var series1 = Guid.NewGuid();
        var series2 = Guid.NewGuid();
        var ep1 = Guid.NewGuid();
        var ep2 = Guid.NewGuid();
        SetupEpisodeResolution(new Dictionary<Guid, Guid>
        {
            { series1, ep1 },
            { series2, ep2 }
        });

        var sut = CreateSut();
        var recs = new Collection<RecommendedItem>
        {
            new() { ItemId = series1, Name = "Series A", ItemType = "Series", Score = 0.9 },
            new() { ItemId = series2, Name = "Series B", ItemType = "Series", Score = 0.8 }
        };

        var result = sut.ResolvePlaylistItemIds(recs, 100);

        // Each series should produce exactly one episode entry
        Assert.Equal(2, result.Length);
        Assert.Equal(ep1, result[0]);
        Assert.Equal(ep2, result[1]);
    }

    [Fact]
    public async Task UpdatePlaylists_WithSeriesRecommendations_ResolvesToEpisodes()
    {
        // Arrange - mixed recommendations with movies and series
        var userId = Guid.NewGuid();
        var movieId = Guid.NewGuid();
        var seriesId = Guid.NewGuid();
        var episodeId = Guid.NewGuid();

        var result = new RecommendationResult
        {
            UserId = userId,
            UserName = "Alice",
            Recommendations = new Collection<RecommendedItem>
            {
                new() { ItemId = movieId, Name = "Movie", ItemType = "Movie", Score = 0.95 },
                new() { ItemId = seriesId, Name = "Series", ItemType = "Series", Score = 0.85 }
            }
        };

        SetupEnabledUsers([result]);
        SetupPlaylistQuery();
        SetupEpisodeResolution(new Dictionary<Guid, Guid> { { seriesId, episodeId } });

        IReadOnlyList<Guid>? capturedItemIds = null;
        _playlistManagerMock.Setup(m => m.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()))
            .Callback<PlaylistCreationRequest>(req => capturedItemIds = req.ItemIdList)
            .ReturnsAsync(new PlaylistCreationResult(Guid.NewGuid().ToString()));

        var sut = CreateSut();

        // Act
        var syncResult = await sut.UpdatePlaylistsForAllUsersAsync(
            new List<RecommendationResult> { result }, CancellationToken.None);

        // Assert - playlist should contain movie ID + resolved episode ID (not series ID)
        Assert.Equal(1, syncResult.PlaylistsCreated);
        Assert.Equal(2, syncResult.TotalItemsAdded);
        Assert.NotNull(capturedItemIds);
        Assert.Equal(2, capturedItemIds.Count);
        Assert.Contains(movieId, capturedItemIds);
        Assert.Contains(episodeId, capturedItemIds);
        Assert.DoesNotContain(seriesId, capturedItemIds);
    }

    private static MediaBrowser.Controller.Playlists.Playlist BuildFakePlaylist(string name)
    {
        // Playlist is a Folder subclass in Jellyfin; using the concrete Playlist type
        // keeps the property surface (Name, Id) intact for the SUT.
        return new MediaBrowser.Controller.Playlists.Playlist
        {
            Id = Guid.NewGuid(),
            Name = name
        };
    }

    private void SetupUserManagerSingleUser(Guid userId, string username)
    {
        var user = new Jellyfin.Database.Implementations.Entities.User(username, "default", "default")
        {
            Id = userId
        };
        _userManagerMock.Setup(m => m.GetUsers()).Returns(new[] { user });
        _userManagerMock.Setup(m => m.GetUserById(userId)).Returns(user);
    }

    private void SetupEnabledUsers(IEnumerable<RecommendationResult> results)
    {
        var users = results.Select(result => new Jellyfin.Database.Implementations.Entities.User(result.UserName, "default", "default") { Id = result.UserId }).ToArray();
        _userManagerMock.Setup(manager => manager.GetUsers()).Returns(users);
        foreach (var user in users) _userManagerMock.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
    }

    private void SetupUserManagerDisabledUser(Guid userId, string username)
    {
        var user = new Jellyfin.Database.Implementations.Entities.User(username, "default", "default")
        {
            Id = userId
        };
        user.SetPermission(Jellyfin.Database.Implementations.Enums.PermissionKind.IsDisabled, true);
        _userManagerMock.Setup(m => m.GetUsers()).Returns(new[] { user });
        _userManagerMock.Setup(m => m.GetUserById(userId)).Returns(user);
    }

    [Fact]
    public async Task UpdatePlaylists_DisabledUserLookupCancelled_Propagates()
    {
        // Cancellation during disabled-user cleanup must propagate rather than
        // masquerade as a failed removal, or the sync would report success.
        var userId = Guid.NewGuid();
        var user = new Jellyfin.Database.Implementations.Entities.User("Disabled", "default", "default") { Id = userId };
        user.SetPermission(Jellyfin.Database.Implementations.Enums.PermissionKind.IsDisabled, true);
        _userManagerMock.Setup(m => m.GetUsers()).Returns(new[] { user });
        _userManagerMock.Setup(m => m.GetUserById(userId)).Throws(new OperationCanceledException());

        var sut = CreateSut();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sut.UpdatePlaylistsForAllUsersAsync(
                new List<RecommendationResult> { CreateResult(userId, "Disabled", 2) },
                CancellationToken.None));
    }

    [Fact]
    public async Task UpdatePlaylists_RosterUnavailableAndLookupCancelled_Propagates()
    {
        // Without a roster every result resolves against the live user record; a
        // cancelled lookup there must propagate instead of degrading to a skip.
        var userId = Guid.NewGuid();
        _userManagerMock.Setup(m => m.GetUsers()).Returns((IEnumerable<Jellyfin.Database.Implementations.Entities.User>)null!);
        _userManagerMock.Setup(m => m.GetUserById(userId)).Throws(new OperationCanceledException());

        var sut = CreateSut();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            sut.UpdatePlaylistsForAllUsersAsync(
                new List<RecommendationResult> { CreateResult(userId, "Alice", 2) },
                CancellationToken.None));
    }

    [Fact]
    public async Task UpdatePlaylists_DisabledUserWithResults_RemovesStalePlaylistsAndSkipsCreation()
    {
        var userId = Guid.NewGuid();
        SetupUserManagerDisabledUser(userId, "Disabled");
        var stale = BuildFakePlaylist(RecommendationPlaylistService.BuildPlaylistName("Disabled"));
        SetupPlaylistLookup(new[] { stale });

        var sut = CreateSut();
        var syncResult = await sut.UpdatePlaylistsForAllUsersAsync(
            new List<RecommendationResult> { CreateResult(userId, "Disabled", 3) },
            CancellationToken.None);

        Assert.Equal(0, syncResult.PlaylistsCreated);
        Assert.Equal(1, syncResult.OldPlaylistsRemoved);
        _playlistManagerMock.Verify(
            m => m.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()),
            Times.Never);
        _libraryManagerMock.Verify(
            m => m.DeleteItem(stale, It.IsAny<DeleteOptions>()),
            Times.Once);
    }

    [Fact]
    public async Task UpdatePlaylists_DisabledUserWithoutResults_RemovesStalePlaylistsViaSweep()
    {
        var aliceId = Guid.NewGuid();
        var alice = new Jellyfin.Database.Implementations.Entities.User("Alice", "default", "default") { Id = aliceId };
        var bobId = Guid.NewGuid();
        var bob = new Jellyfin.Database.Implementations.Entities.User("Bob", "default", "default") { Id = bobId };
        bob.SetPermission(Jellyfin.Database.Implementations.Enums.PermissionKind.IsDisabled, true);
        _userManagerMock.Setup(m => m.GetUsers()).Returns(new[] { alice, bob });
        _userManagerMock.Setup(m => m.GetUserById(aliceId)).Returns(alice);
        _userManagerMock.Setup(m => m.GetUserById(bobId)).Returns(bob);

        var bobStale = BuildFakePlaylist(RecommendationPlaylistService.BuildPlaylistName("Bob"));
        SetupPlaylistLookup(new BaseItem[] { bobStale });
        _playlistManagerMock.Setup(m => m.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()))
            .ReturnsAsync(new PlaylistCreationResult(Guid.NewGuid().ToString()));

        var sut = CreateSut();
        var syncResult = await sut.UpdatePlaylistsForAllUsersAsync(
            new List<RecommendationResult> { CreateResult(aliceId, "Alice", 2) },
            CancellationToken.None);

        Assert.Equal(1, syncResult.PlaylistsCreated);
        Assert.Equal(1, syncResult.OldPlaylistsRemoved);
        _libraryManagerMock.Verify(
            m => m.DeleteItem(bobStale, It.IsAny<DeleteOptions>()),
            Times.Once);
    }

    [Fact]
    public async Task RemoveAllRecommendationPlaylists_ExactNameMatch_IsRemoved()
    {
        var userId = Guid.NewGuid();
        SetupUserManagerSingleUser(userId, "Alice");
        var managed = BuildFakePlaylist(RecommendationPlaylistService.BuildPlaylistName("Alice"));
        SetupPlaylistLookup(new[] { managed });

        var sut = CreateSut();
        var removed = await sut.RemoveAllRecommendationPlaylistsAsync(CancellationToken.None);

        Assert.Equal(1, removed);
        _libraryManagerMock.Verify(
            m => m.DeleteItem(managed, It.IsAny<DeleteOptions>()),
            Times.Once);
    }

    [Fact]
    public async Task RemoveAllRecommendationPlaylists_NumericSuffix_IsRemoved()
    {
        // Jellyfin auto-appends numeric suffixes to disambiguate identical playlist names.
        // We must recognize e.g. "Recommended for Alice1", "Alice2", "Alice42" as managed.
        var userId = Guid.NewGuid();
        SetupUserManagerSingleUser(userId, "Alice");
        var expected = RecommendationPlaylistService.BuildPlaylistName("Alice");
        var suffix1 = BuildFakePlaylist(expected + "1");
        var suffix42 = BuildFakePlaylist(expected + "42");
        SetupPlaylistLookup(new[] { suffix1, suffix42 });

        var sut = CreateSut();
        var removed = await sut.RemoveAllRecommendationPlaylistsAsync(CancellationToken.None);

        Assert.Equal(2, removed);
        _libraryManagerMock.Verify(m => m.DeleteItem(suffix1, It.IsAny<DeleteOptions>()), Times.Once);
        _libraryManagerMock.Verify(m => m.DeleteItem(suffix42, It.IsAny<DeleteOptions>()), Times.Once);
    }

    [Fact]
    public async Task RemoveAllRecommendationPlaylists_NonNumericSuffix_IsPreserved()
    {
        // A user who manually copied our playlist and appended a custom suffix
        // (e.g. "Recommended for Alice_Backup") must NOT be silently deleted.
        var userId = Guid.NewGuid();
        SetupUserManagerSingleUser(userId, "Alice");
        var expected = RecommendationPlaylistService.BuildPlaylistName("Alice");
        var manual = BuildFakePlaylist(expected + "_ManualCopy");
        var alsoManual = BuildFakePlaylist(expected + " Extra");
        SetupPlaylistLookup(new[] { manual, alsoManual });

        var sut = CreateSut();
        var removed = await sut.RemoveAllRecommendationPlaylistsAsync(CancellationToken.None);

        Assert.Equal(0, removed);
        _libraryManagerMock.Verify(
            m => m.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()),
            Times.Never);
    }

    [Fact]
    public async Task RemoveAllRecommendationPlaylists_NameThatIsPrefixOfExpected_IsPreserved()
    {
        // Critical defense: a playlist named for another user whose username is a prefix of the current user's must NOT be deleted (this is the case the "AllDigit" check was explicitly introduced to prevent - see the guard comment in the SUT).
        var userId = Guid.NewGuid();
        SetupUserManagerSingleUser(userId, "Alice");
        var otherUsersPlaylist = BuildFakePlaylist(RecommendationPlaylistService.BuildPlaylistName("Al"));
        SetupPlaylistLookup(new[] { otherUsersPlaylist });

        var sut = CreateSut();
        var removed = await sut.RemoveAllRecommendationPlaylistsAsync(CancellationToken.None);

        Assert.Equal(0, removed);
        _libraryManagerMock.Verify(
            m => m.DeleteItem(otherUsersPlaylist, It.IsAny<DeleteOptions>()),
            Times.Never);
    }

    [Fact]
    public async Task RemoveAllRecommendationPlaylists_UnrelatedPlaylist_IsPreserved()
    {
        // A user-created playlist with no relation to our name pattern must be untouched.
        var userId = Guid.NewGuid();
        SetupUserManagerSingleUser(userId, "Alice");
        var unrelated = BuildFakePlaylist("My Favorite 80s Movies");
        SetupPlaylistLookup(new[] { unrelated });

        var sut = CreateSut();
        var removed = await sut.RemoveAllRecommendationPlaylistsAsync(CancellationToken.None);

        Assert.Equal(0, removed);
        _libraryManagerMock.Verify(
            m => m.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()),
            Times.Never);
    }

    [Fact]
    public async Task RemoveAllRecommendationPlaylists_UserNotFound_ReturnsZeroWithoutError()
    {
        // If GetUserById returns null, the SUT must silently skip that user (not throw).
        var userId = Guid.NewGuid();
        var user = new Jellyfin.Database.Implementations.Entities.User("Ghost", "default", "default") { Id = userId };
        _userManagerMock.Setup(m => m.GetUsers()).Returns(new[] { user });
        _userManagerMock
            .Setup(m => m.GetUserById(userId))
            .Returns((Jellyfin.Database.Implementations.Entities.User?)null);

        var sut = CreateSut();
        var removed = await sut.RemoveAllRecommendationPlaylistsAsync(CancellationToken.None);

        Assert.Equal(0, removed);
        _libraryManagerMock.Verify(
            m => m.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()),
            Times.Never);
    }

    [Fact]
    public async Task UpdatePlaylists_UserDeletedAfterRosterLoad_DoesNotResolveItemsOrCreatePlaylist()
    {
        var userId = Guid.NewGuid();
        SetupUserManagerSingleUser(userId, "Deleted");
        _userManagerMock.Setup(manager => manager.GetUserById(userId)).Returns((Jellyfin.Database.Implementations.Entities.User?)null);
        var recommendation = CreateResult(userId, "Deleted", 3);
        recommendation.Recommendations[0].ItemType = "Series";
        var result = await CreateSut().UpdatePlaylistsForAllUsersAsync([recommendation], CancellationToken.None);

        Assert.Equal(0, result.PlaylistsCreated);
        _playlistManagerMock.Verify(manager => manager.CreatePlaylist(It.IsAny<MediaBrowser.Model.Playlists.PlaylistCreationRequest>()), Times.Never);
        _libraryManagerMock.Verify(manager => manager.GetItemList(It.Is<InternalItemsQuery>(query => query.IncludeItemTypes.Contains(BaseItemKind.Episode))), Times.Never);
    }

    [Fact]
    public async Task RemoveAllRecommendationPlaylists_MixedManagedAndUnrelated_OnlyManagedRemoved()
    {
        // End-to-end sanity check: ensure only the exact managed names are removed
        // while all other playlists remain in place.
        var userId = Guid.NewGuid();
        SetupUserManagerSingleUser(userId, "Alice");
        var expected = RecommendationPlaylistService.BuildPlaylistName("Alice");

        var managedExact = BuildFakePlaylist(expected);
        var managedNumeric = BuildFakePlaylist(expected + "3");
        var otherUser = BuildFakePlaylist(RecommendationPlaylistService.BuildPlaylistName("Bob"));
        var manualCopy = BuildFakePlaylist(expected + "_Copy");
        var unrelated = BuildFakePlaylist("Weekend Watchlist");

        SetupPlaylistLookup(new BaseItem[] { managedExact, managedNumeric, otherUser, manualCopy, unrelated });

        var sut = CreateSut();
        var removed = await sut.RemoveAllRecommendationPlaylistsAsync(CancellationToken.None);

        Assert.Equal(2, removed);
        _libraryManagerMock.Verify(m => m.DeleteItem(managedExact, It.IsAny<DeleteOptions>()), Times.Once);
        _libraryManagerMock.Verify(m => m.DeleteItem(managedNumeric, It.IsAny<DeleteOptions>()), Times.Once);
        _libraryManagerMock.Verify(m => m.DeleteItem(otherUser, It.IsAny<DeleteOptions>()), Times.Never);
        _libraryManagerMock.Verify(m => m.DeleteItem(manualCopy, It.IsAny<DeleteOptions>()), Times.Never);
        _libraryManagerMock.Verify(m => m.DeleteItem(unrelated, It.IsAny<DeleteOptions>()), Times.Never);
    }

    /// <summary>
    ///     Sets up the playlist-lookup query to return the given items for both the
    ///     initial existence probe and the subsequent cleanup lookup.
    /// </summary>
    private void SetupPlaylistLookup(IEnumerable<BaseItem> playlists)
    {
        var list = playlists.ToList();
        _libraryManagerMock
            .Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q =>
                q.IncludeItemTypes != null &&
                q.IncludeItemTypes.Length == 1 &&
                q.IncludeItemTypes[0] == BaseItemKind.Playlist)))
            .Returns(list);
    }

    [Fact]
    public async Task UpdatePlaylists_CreatesNewPlaylistBeforeDeletingOldOnes()
    {
        // The order of side effects must be: Create -> Delete. If deletion ran first
        // and creation later failed, the user would be left with nothing.
        var userId = Guid.NewGuid();
        SetupUserManagerSingleUser(userId, "Alice");

        var oldPlaylist = BuildFakePlaylist(RecommendationPlaylistService.BuildPlaylistName("Alice"));
        oldPlaylist.OwnerUserId = userId;
        SetupPlaylistLookup(new[] { oldPlaylist });

        var operations = new List<string>();
        _playlistManagerMock
            .Setup(m => m.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()))
            .Callback<PlaylistCreationRequest>(_ => operations.Add("Create"))
            .ReturnsAsync(new PlaylistCreationResult(Guid.NewGuid().ToString()));
        _libraryManagerMock
            .Setup(m => m.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()))
            .Callback<BaseItem, DeleteOptions>((_, _) => operations.Add("Delete"));

        var sut = CreateSut();
        var syncResult = await sut.UpdatePlaylistsForAllUsersAsync(
            new List<RecommendationResult> { CreateResult(userId, "Alice", 3) },
            CancellationToken.None);

        Assert.Equal(1, syncResult.PlaylistsCreated);
        Assert.Equal(1, syncResult.OldPlaylistsRemoved);
        Assert.Equal(new[] { "Create", "Delete" }, operations);
    }

    [Fact]
    public async Task UpdatePlaylists_DoesNotDeleteFreshlyCreatedPlaylist()
    {
        // The cleanup pass runs against ALL managed-named playlists including the one we just created. The SUT must exclude the freshly created ID; otherwise it would delete its own new playlist.
        var userId = Guid.NewGuid();
        SetupUserManagerSingleUser(userId, "Alice");

        var newPlaylistId = Guid.NewGuid();
        var freshlyCreated = new MediaBrowser.Controller.Playlists.Playlist
        {
            Id = newPlaylistId,
            Name = RecommendationPlaylistService.BuildPlaylistName("Alice")
        };
        SetupPlaylistLookup(new BaseItem[] { freshlyCreated });

        _playlistManagerMock
            .Setup(m => m.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()))
            .ReturnsAsync(new PlaylistCreationResult(newPlaylistId.ToString()));

        var sut = CreateSut();
        var syncResult = await sut.UpdatePlaylistsForAllUsersAsync(
            new List<RecommendationResult> { CreateResult(userId, "Alice", 3) },
            CancellationToken.None);

        Assert.Equal(1, syncResult.PlaylistsCreated);
        Assert.Equal(0, syncResult.OldPlaylistsRemoved);
        _libraryManagerMock.Verify(
            m => m.DeleteItem(freshlyCreated, It.IsAny<DeleteOptions>()),
            Times.Never);
    }

    [Fact]
    public async Task UpdatePlaylists_NoRecommendations_StillRemovesStalePlaylists()
    {
        // When a user has zero recommendations we skip creation but MUST still clean
        // up any stale managed playlists so the user doesn't keep seeing outdated data.
        var userId = Guid.NewGuid();
        SetupUserManagerSingleUser(userId, "Alice");

        var stale = BuildFakePlaylist(RecommendationPlaylistService.BuildPlaylistName("Alice"));
        SetupPlaylistLookup(new[] { stale });

        var sut = CreateSut();
        var syncResult = await sut.UpdatePlaylistsForAllUsersAsync(
            new List<RecommendationResult> { CreateResult(userId, "Alice", 0) },
            CancellationToken.None);

        Assert.Equal(0, syncResult.PlaylistsCreated);
        Assert.Equal(1, syncResult.OldPlaylistsRemoved);
        _playlistManagerMock.Verify(
            m => m.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()),
            Times.Never);
        _libraryManagerMock.Verify(
            m => m.DeleteItem(stale, It.IsAny<DeleteOptions>()),
            Times.Once);
    }

    [Fact]
    public async Task UpdatePlaylists_NoResolvableItems_StillRemovesStalePlaylists()
    {
        // A recommendation list of only unresolvable series (no episodes on disk) yields zero playable items. The SUT must skip creation but still remove stale playlists so the user isn't stuck with outdated recommendations.
        var userId = Guid.NewGuid();
        SetupUserManagerSingleUser(userId, "Alice");

        var stale = BuildFakePlaylist(RecommendationPlaylistService.BuildPlaylistName("Alice"));
        SetupPlaylistLookup(new[] { stale });

        // Series exists in the recommendations, but the library returns no episodes.
        _libraryManagerMock
            .Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q =>
                q.IncludeItemTypes != null &&
                q.IncludeItemTypes.Length == 1 &&
                q.IncludeItemTypes[0] == BaseItemKind.Episode)))
            .Returns(new List<BaseItem>());

        var recs = new Collection<RecommendedItem>
        {
            new() { ItemId = Guid.NewGuid(), Name = "Ghost Series", ItemType = "Series", Score = 0.9 }
        };
        var result = new RecommendationResult
        {
            UserId = userId,
            UserName = "Alice",
            Recommendations = recs
        };

        var sut = CreateSut();
        var syncResult = await sut.UpdatePlaylistsForAllUsersAsync(
            new List<RecommendationResult> { result },
            CancellationToken.None);

        Assert.Equal(0, syncResult.PlaylistsCreated);
        Assert.Equal(1, syncResult.OldPlaylistsRemoved);
        _playlistManagerMock.Verify(
            m => m.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()),
            Times.Never);
        _libraryManagerMock.Verify(
            m => m.DeleteItem(stale, It.IsAny<DeleteOptions>()),
            Times.Once);
    }

    [Fact]
    public async Task UpdatePlaylists_CreationReturnsEmptyId_CountsAsFailureAndPreservesOldPlaylists()
    {
        // Jellyfin's CreatePlaylist can return an empty ID under edge conditions (e.g. permission failure).
        var userId = Guid.NewGuid();
        SetupUserManagerSingleUser(userId, "Alice");

        var oldPlaylist = BuildFakePlaylist(RecommendationPlaylistService.BuildPlaylistName("Alice"));
        SetupPlaylistLookup(new[] { oldPlaylist });

        _playlistManagerMock
            .Setup(m => m.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()))
            .ReturnsAsync(new PlaylistCreationResult(string.Empty));

        var sut = CreateSut();
        var syncResult = await sut.UpdatePlaylistsForAllUsersAsync(
            new List<RecommendationResult> { CreateResult(userId, "Alice", 3) },
            CancellationToken.None);

        Assert.Equal(0, syncResult.PlaylistsCreated);
        Assert.Equal(1, syncResult.PlaylistsFailed);
        Assert.Equal(0, syncResult.OldPlaylistsRemoved);
        _libraryManagerMock.Verify(
            m => m.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()),
            Times.Never);
    }

    [Fact]
    public async Task UpdatePlaylists_CreationThrows_PreservesOldPlaylists()
    {
        // When creation throws, we count it as a failure and MUST NOT delete old
        // playlists - otherwise a transient error would wipe the user's playlist.
        var userId = Guid.NewGuid();
        SetupUserManagerSingleUser(userId, "Alice");

        var oldPlaylist = BuildFakePlaylist(RecommendationPlaylistService.BuildPlaylistName("Alice"));
        SetupPlaylistLookup(new[] { oldPlaylist });

        _playlistManagerMock
            .Setup(m => m.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()))
            .ThrowsAsync(new InvalidOperationException("transient"));

        var sut = CreateSut();
        var syncResult = await sut.UpdatePlaylistsForAllUsersAsync(
            new List<RecommendationResult> { CreateResult(userId, "Alice", 3) },
            CancellationToken.None);

        Assert.Equal(0, syncResult.PlaylistsCreated);
        Assert.Equal(1, syncResult.PlaylistsFailed);
        Assert.Equal(0, syncResult.OldPlaylistsRemoved);
        _libraryManagerMock.Verify(
            m => m.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()),
            Times.Never);
    }

    /// <summary>
    ///     Builds an <see cref="Episode"/> with explicit season/episode indexes and path.
    /// </summary>
    private static Episode BuildEpisode(int? season, int? episode, string path = "/media/ep.mkv")
    {
        return new Episode
        {
            Id = Guid.NewGuid(),
            ParentIndexNumber = season,
            IndexNumber = episode,
            Path = path
        };
    }

    [Fact]
    public void ResolvePlaylistItemIds_RespectsMaxItems()
    {
        var sut = CreateSut();
        var recs = new Collection<RecommendedItem>
        {
            new() { ItemId = Guid.NewGuid(), Name = "M1", ItemType = "Movie", Score = 0.9 },
            new() { ItemId = Guid.NewGuid(), Name = "M2", ItemType = "Movie", Score = 0.8 },
            new() { ItemId = Guid.NewGuid(), Name = "M3", ItemType = "Movie", Score = 0.7 },
            new() { ItemId = Guid.NewGuid(), Name = "M4", ItemType = "Movie", Score = 0.6 }
        };

        var result = sut.ResolvePlaylistItemIds(recs, maxItems: 2);

        Assert.Equal(2, result.Length);
        Assert.Equal(recs[0].ItemId, result[0]);
        Assert.Equal(recs[1].ItemId, result[1]);
    }

    [Fact]
    public void ResolvePlaylistItemIds_UnresolvableSeries_BackfillsFromLaterCandidates()
    {
        // A series without episodes is skipped, and the resolver continues iterating so
        // the final list still reaches maxItems whenever enough valid candidates remain.
        var brokenSeries = Guid.NewGuid();
        var validSeries = Guid.NewGuid();
        var validEpisode = Guid.NewGuid();
        var trailingMovie = Guid.NewGuid();

        _libraryManagerMock
            .Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q =>
                q.IncludeItemTypes != null &&
                q.IncludeItemTypes.Length == 1 &&
                q.IncludeItemTypes[0] == BaseItemKind.Episode)))
            .Returns<InternalItemsQuery>(query =>
            {
                if (query.AncestorIds is { Length: > 0 } && query.AncestorIds[0] == validSeries)
                {
                    return new List<BaseItem> { new Episode { Id = validEpisode, Path = "/media/ep.mkv" } };
                }

                return new List<BaseItem>();
            });

        var sut = CreateSut();
        var recs = new Collection<RecommendedItem>
        {
            new() { ItemId = brokenSeries, Name = "Broken", ItemType = "Series", Score = 0.95 },
            new() { ItemId = validSeries, Name = "Valid", ItemType = "Series", Score = 0.90 },
            new() { ItemId = trailingMovie, Name = "Movie", ItemType = "Movie", Score = 0.80 }
        };

        var result = sut.ResolvePlaylistItemIds(recs, maxItems: 2);

        Assert.Equal(2, result.Length);
        Assert.Equal(validEpisode, result[0]);
        Assert.Equal(trailingMovie, result[1]);
    }

    [Fact]
    public void ResolvePlaylistItemIds_SeriesResolution_DeprioritizesSpecials()
    {
        // When a series has both a specials episode (season 0) and a regular pilot,
        // the resolver must pick the pilot (S01E01), not the special (S00E01).
        var seriesId = Guid.NewGuid();
        var specialEpisode = BuildEpisode(season: 0, episode: 1);
        var pilotEpisode = BuildEpisode(season: 1, episode: 1);

        _libraryManagerMock
            .Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q =>
                q.IncludeItemTypes != null &&
                q.IncludeItemTypes.Length == 1 &&
                q.IncludeItemTypes[0] == BaseItemKind.Episode)))
            .Returns(new List<BaseItem> { specialEpisode, pilotEpisode });

        var sut = CreateSut();
        var recs = new Collection<RecommendedItem>
        {
            new() { ItemId = seriesId, Name = "Show", ItemType = "Series", Score = 0.9 }
        };

        var result = sut.ResolvePlaylistItemIds(recs, 100);

        var resultItem = Assert.Single(result);
        Assert.Equal(pilotEpisode.Id, resultItem);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeSeriesDeliveryNeverUsesASpecialWhenNoRegularUnseenEpisodeRemains(bool regularUnseen)
    {
        var user = new Jellyfin.Database.Implementations.Entities.User("viewer", "test", "test");
        var playlists = new Dictionary<Guid, MediaBrowser.Controller.Playlists.Playlist>();
        ArrangeOwnedInventory(user, playlists);
        var series = new Series { Id = Guid.NewGuid(), Path = "/media/series" };
        var special = BuildEpisode(season: 0, episode: 1);
        var pilot = BuildEpisode(season: 1, episode: 1);
        _libraryManagerMock.Setup(library => library.GetItemById(series.Id)).Returns(series);
        _libraryManagerMock.Setup(library => library.GetItemById(special.Id)).Returns(special);
        _libraryManagerMock.Setup(library => library.GetItemById(pilot.Id)).Returns(pilot);
        _libraryManagerMock.Setup(library => library.GetItemIds(It.IsAny<InternalItemsQuery>())).Returns([series.Id, special.Id, pilot.Id]);
        _libraryManagerMock.Setup(library => library.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => query.IncludeItemTypes.Contains(BaseItemKind.Episode) ? [special, pilot] : playlists.Values.Cast<BaseItem>().ToArray());
        var data = new Mock<IUserDataManager>();
        data.Setup(manager => manager.GetUserData(user, It.IsAny<BaseItem>())).Returns((Jellyfin.Database.Implementations.Entities.User _, BaseItem item) => new UserItemData { Key = "own episode", Played = item.Id == pilot.Id && !regularUnseen });
        Guid[]? delivered = null;
        _playlistManagerMock.Setup(manager => manager.CreatePlaylist(It.IsAny<PlaylistCreationRequest>())).Returns((PlaylistCreationRequest request) =>
        {
            delivered = request.ItemIdList.ToArray();
            var created = new MediaBrowser.Controller.Playlists.Playlist { Id = Guid.NewGuid(), OwnerUserId = user.Id };
            playlists[created.Id] = created;
            return Task.FromResult(new PlaylistCreationResult(created.Id.ToString()));
        });
        var service = CreateSut(data.Object);
        var result = await service.UpdatePlaylistsForAllUsersAsync([new RecommendationResult { UserId = user.Id, UserName = user.Username, Recommendations = [new() { ItemId = series.Id, ItemType = "Series" }] }], TestContext.Current.CancellationToken);
        Assert.Equal(regularUnseen ? 1 : 0, result.PlaylistsCreated);
        if (regularUnseen) Assert.Equal(pilot.Id, Assert.Single(delivered!));
        else Assert.Null(delivered);
    }

    [Fact]
    public void ResolvePlaylistItemIds_SeriesResolution_SortsBySeasonThenEpisode()
    {
        // Given an arbitrarily ordered mix of episodes across multiple seasons,
        // the resolver must pick S01E01 as the "first" episode.
        var seriesId = Guid.NewGuid();
        var s2e5 = BuildEpisode(2, 5);
        var s1e3 = BuildEpisode(1, 3);
        var s1e1 = BuildEpisode(1, 1);
        var s3e1 = BuildEpisode(3, 1);

        _libraryManagerMock
            .Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q =>
                q.IncludeItemTypes != null &&
                q.IncludeItemTypes.Length == 1 &&
                q.IncludeItemTypes[0] == BaseItemKind.Episode)))
            .Returns(new List<BaseItem> { s2e5, s1e3, s1e1, s3e1 });

        var sut = CreateSut();
        var recs = new Collection<RecommendedItem>
        {
            new() { ItemId = seriesId, Name = "Show", ItemType = "Series", Score = 0.9 }
        };

        var result = sut.ResolvePlaylistItemIds(recs, 100);

        var resultItem = Assert.Single(result);
        Assert.Equal(s1e1.Id, resultItem);
    }

    [Fact]
    public void ResolvePlaylistItemIds_SeriesResolution_SkipsEpisodesWithoutPath()
    {
        // Episodes without a file path represent unavailable media (metadata-only stubs)
        // and must never end up as the resolved first episode.
        var seriesId = Guid.NewGuid();
        var missingPathEpisode = BuildEpisode(1, 1, path: string.Empty);
        var playableEpisode = BuildEpisode(1, 2);

        _libraryManagerMock
            .Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q =>
                q.IncludeItemTypes != null &&
                q.IncludeItemTypes.Length == 1 &&
                q.IncludeItemTypes[0] == BaseItemKind.Episode)))
            .Returns(new List<BaseItem> { missingPathEpisode, playableEpisode });

        var sut = CreateSut();
        var recs = new Collection<RecommendedItem>
        {
            new() { ItemId = seriesId, Name = "Show", ItemType = "Series", Score = 0.9 }
        };

        var result = sut.ResolvePlaylistItemIds(recs, 100);

        var resultItem = Assert.Single(result);
        Assert.Equal(playableEpisode.Id, resultItem);
    }

    [Theory]
    [InlineData("Series")]
    [InlineData("series")]
    [InlineData("SERIES")]
    [InlineData("SeRiEs")]
    public void ResolvePlaylistItemIds_SeriesTypeMatch_IsCaseInsensitive(string itemType)
    {
        // The ItemType string arrives from serialized recommendation payloads and may vary in casing across engine versions.
        var seriesId = Guid.NewGuid();
        var episodeId = Guid.NewGuid();
        SetupEpisodeResolution(new Dictionary<Guid, Guid> { { seriesId, episodeId } });

        var sut = CreateSut();
        var recs = new Collection<RecommendedItem>
        {
            new() { ItemId = seriesId, Name = "Show", ItemType = itemType, Score = 0.9 }
        };

        var result = sut.ResolvePlaylistItemIds(recs, 100);

        var resultItem = Assert.Single(result);
        Assert.Equal(episodeId, resultItem);
    }

    [Fact]
    public async Task RemoveAllRecommendationPlaylists_MultipleUsers_AggregatesRemovedCount()
    {
        // With two users each owning a managed playlist, the returned total must equal
        // the sum of removals across all users.
        var aliceId = Guid.NewGuid();
        var bobId = Guid.NewGuid();
        var alice = new Jellyfin.Database.Implementations.Entities.User("Alice", "default", "default") { Id = aliceId };
        var bob = new Jellyfin.Database.Implementations.Entities.User("Bob", "default", "default") { Id = bobId };
        _userManagerMock.Setup(m => m.GetUsers()).Returns(new[] { alice, bob });
        _userManagerMock.Setup(m => m.GetUserById(aliceId)).Returns(alice);
        _userManagerMock.Setup(m => m.GetUserById(bobId)).Returns(bob);

        var alicePlaylist = BuildFakePlaylist(RecommendationPlaylistService.BuildPlaylistName("Alice"));
        var bobPlaylist = BuildFakePlaylist(RecommendationPlaylistService.BuildPlaylistName("Bob"));

        // The library query is called once per user; return the full set both times and
        // let the SUT filter by each user's expected name.
        SetupPlaylistLookup(new BaseItem[] { alicePlaylist, bobPlaylist });

        var sut = CreateSut();
        var removed = await sut.RemoveAllRecommendationPlaylistsAsync(CancellationToken.None);

        Assert.Equal(2, removed);
        _libraryManagerMock.Verify(m => m.DeleteItem(alicePlaylist, It.IsAny<DeleteOptions>()), Times.Once);
        _libraryManagerMock.Verify(m => m.DeleteItem(bobPlaylist, It.IsAny<DeleteOptions>()), Times.Once);
    }

    [Fact]
    public async Task RemoveAllRecommendationPlaylists_OneUserThrows_ContinuesWithRemainingUsers()
    {
        // A failure while processing one user must not abort the whole cleanup; other
        // users' playlists must still be removed.
        var aliceId = Guid.NewGuid();
        var bobId = Guid.NewGuid();
        var alice = new Jellyfin.Database.Implementations.Entities.User("Alice", "default", "default") { Id = aliceId };
        var bob = new Jellyfin.Database.Implementations.Entities.User("Bob", "default", "default") { Id = bobId };
        _userManagerMock.Setup(m => m.GetUsers()).Returns(new[] { alice, bob });
        _userManagerMock.Setup(m => m.GetUserById(aliceId)).Throws(new InvalidOperationException("db hiccup"));
        _userManagerMock.Setup(m => m.GetUserById(bobId)).Returns(bob);

        var bobPlaylist = BuildFakePlaylist(RecommendationPlaylistService.BuildPlaylistName("Bob"));
        SetupPlaylistLookup(new BaseItem[] { bobPlaylist });

        var sut = CreateSut();
        var removed = await sut.RemoveAllRecommendationPlaylistsAsync(CancellationToken.None);

        Assert.Equal(1, removed);
        _libraryManagerMock.Verify(m => m.DeleteItem(bobPlaylist, It.IsAny<DeleteOptions>()), Times.Once);
    }

    [Fact]
    public async Task RemoveAllRecommendationPlaylists_CancellationRespected()
    {
        var userId = Guid.NewGuid();
        SetupUserManagerSingleUser(userId, "Alice");

        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();

        var sut = CreateSut();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            sut.RemoveAllRecommendationPlaylistsAsync(cts.Token));

        _libraryManagerMock.Verify(
            m => m.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()),
            Times.Never);
    }

    [Fact]
    public async Task UpdatePlaylists_DisabledUserCleanupThrows_ContinuesWithRemainingUsers()
    {
        // A cleanup failure for one disabled user must not stop synchronization
        // before remaining users are processed.
        var aliceId = Guid.NewGuid();
        var alice = new Jellyfin.Database.Implementations.Entities.User("Alice", "default", "default") { Id = aliceId };
        var bobId = Guid.NewGuid();
        var bob = new Jellyfin.Database.Implementations.Entities.User("Bob", "default", "default") { Id = bobId };
        bob.SetPermission(Jellyfin.Database.Implementations.Enums.PermissionKind.IsDisabled, true);
        _userManagerMock.Setup(m => m.GetUsers()).Returns(new[] { alice, bob });
        _userManagerMock.Setup(m => m.GetUserById(aliceId)).Returns(alice);
        _userManagerMock.Setup(m => m.GetUserById(bobId)).Throws(new InvalidOperationException("db hiccup"));
        SetupPlaylistQuery();
        _playlistManagerMock.Setup(m => m.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()))
            .ReturnsAsync(new PlaylistCreationResult(Guid.NewGuid().ToString()));

        var sut = CreateSut();
        var syncResult = await sut.UpdatePlaylistsForAllUsersAsync(
            new List<RecommendationResult>
            {
                CreateResult(bobId, "Bob", 3),
                CreateResult(aliceId, "Alice", 2)
            },
            CancellationToken.None);

        Assert.Equal(1, syncResult.PlaylistsCreated);
        Assert.Equal(0, syncResult.PlaylistsFailed);
        Assert.Equal(0, syncResult.OldPlaylistsRemoved);
        _pluginLogMock.Verify(
            m => m.LogWarning(
                "PlaylistSync",
                It.Is<string>(s => s.Contains("Failed to remove stale playlists", StringComparison.Ordinal)),
                It.IsAny<Exception?>(),
                It.IsAny<ILogger?>()),
            Times.Once);
    }

    [Fact]
    public async Task UpdatePlaylists_GetUsersReturnsNull_StillSyncsEnabledUsers()
    {
        // A null user roster must degrade to "no disabled users" instead of throwing,
        // so enabled users still get their playlists.
        var aliceId = Guid.NewGuid();
        var alice = new Jellyfin.Database.Implementations.Entities.User("Alice", "default", "default") { Id = aliceId };
        _userManagerMock.Setup(m => m.GetUsers()).Returns((IEnumerable<Jellyfin.Database.Implementations.Entities.User>)null!);
        _userManagerMock.Setup(m => m.GetUserById(aliceId)).Returns(alice);
        SetupPlaylistQuery();
        _playlistManagerMock.Setup(m => m.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()))
            .ReturnsAsync(new PlaylistCreationResult(Guid.NewGuid().ToString()));

        var sut = CreateSut();
        var syncResult = await sut.UpdatePlaylistsForAllUsersAsync(
            new List<RecommendationResult> { CreateResult(aliceId, "Alice", 2) },
            CancellationToken.None);

        Assert.Equal(1, syncResult.PlaylistsCreated);
        Assert.Equal(0, syncResult.OldPlaylistsRemoved);
    }

    [Fact]
    public async Task UpdatePlaylists_GetUsersThrows_ContinuesSyncForEnabledUsers()
    {
        // A roster failure must not abort the sync: disabled-user cleanup is skipped
        // with a warning while enabled users are still processed.
        var aliceId = Guid.NewGuid();
        var alice = new Jellyfin.Database.Implementations.Entities.User("Alice", "default", "default") { Id = aliceId };
        _userManagerMock.Setup(m => m.GetUsers()).Throws(new InvalidOperationException("db hiccup"));
        _userManagerMock.Setup(m => m.GetUserById(aliceId)).Returns(alice);
        SetupPlaylistQuery();
        _playlistManagerMock.Setup(m => m.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()))
            .ReturnsAsync(new PlaylistCreationResult(Guid.NewGuid().ToString()));

        var sut = CreateSut();
        var syncResult = await sut.UpdatePlaylistsForAllUsersAsync(
            new List<RecommendationResult> { CreateResult(aliceId, "Alice", 2) },
            CancellationToken.None);

        Assert.Equal(1, syncResult.PlaylistsCreated);
        Assert.Equal(0, syncResult.PlaylistsFailed);
        _pluginLogMock.Verify(
            m => m.LogWarning(
                "PlaylistSync",
                It.Is<string>(s => s.Contains("Failed to list disabled users", StringComparison.Ordinal)),
                It.IsAny<Exception?>(),
                It.IsAny<ILogger?>()),
            Times.Once);
    }

    [Fact]
    public async Task UpdatePlaylists_GetUsersThrowsCancellation_Rethrows()
    {
        // Cancellation while listing users must propagate instead of degrading to an empty set.
        _userManagerMock.Setup(m => m.GetUsers()).Throws(new OperationCanceledException());

        var sut = CreateSut();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            sut.UpdatePlaylistsForAllUsersAsync(
                new List<RecommendationResult> { CreateResult(Guid.NewGuid(), "Alice", 2) },
                CancellationToken.None));

        _playlistManagerMock.Verify(
            m => m.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()),
            Times.Never);
    }

    [Fact]
    public async Task UpdatePlaylists_DisabledSweepLookupThrows_ContinuesSync()
    {
        // Mirrors RemoveAllRecommendationPlaylists_OneUserThrows: a cleanup failure for a
        // disabled user must not fail the whole sync.
        var bobId = Guid.NewGuid();
        var bob = new Jellyfin.Database.Implementations.Entities.User("Bob", "default", "default") { Id = bobId };
        bob.SetPermission(Jellyfin.Database.Implementations.Enums.PermissionKind.IsDisabled, true);
        _userManagerMock.Setup(m => m.GetUsers()).Returns(new[] { bob });
        _userManagerMock.Setup(m => m.GetUserById(bobId)).Returns(bob);
        _libraryManagerMock
            .Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q =>
                q.IncludeItemTypes != null &&
                q.IncludeItemTypes.Length == 1 &&
                q.IncludeItemTypes[0] == BaseItemKind.Playlist)))
            .Throws(new InvalidOperationException("db hiccup"));

        var sut = CreateSut();
        var syncResult = await sut.UpdatePlaylistsForAllUsersAsync(
            new List<RecommendationResult>(),
            CancellationToken.None);

        Assert.Equal(0, syncResult.PlaylistsCreated);
        Assert.Equal(0, syncResult.OldPlaylistsRemoved);
        _pluginLogMock.Verify(
            m => m.LogWarning(
                "PlaylistSync",
                It.Is<string>(s => s.Contains("Failed to remove stale playlists", StringComparison.Ordinal)),
                It.IsAny<Exception?>(),
                It.IsAny<ILogger?>()),
            Times.Once);
    }

    [Fact]
    public async Task UpdatePlaylists_DisabledSweepCancellation_Rethrows()
    {
        // Cancellation during disabled-user cleanup must propagate instead of being swallowed.
        var bobId = Guid.NewGuid();
        var bob = new Jellyfin.Database.Implementations.Entities.User("Bob", "default", "default") { Id = bobId };
        bob.SetPermission(Jellyfin.Database.Implementations.Enums.PermissionKind.IsDisabled, true);
        _userManagerMock.Setup(m => m.GetUsers()).Returns(new[] { bob });
        _userManagerMock.Setup(m => m.GetUserById(bobId)).Returns(bob);
        _libraryManagerMock
            .Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q =>
                q.IncludeItemTypes != null &&
                q.IncludeItemTypes.Length == 1 &&
                q.IncludeItemTypes[0] == BaseItemKind.Playlist)))
            .Throws(new OperationCanceledException());

        var sut = CreateSut();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            sut.UpdatePlaylistsForAllUsersAsync(
                new List<RecommendationResult>(),
                CancellationToken.None));
    }

    [Fact]
    public async Task UpdatePlaylists_RosterUnavailable_DisabledUserResolvedViaLookup_RemovesStaleAndSkipsCreation()
    {
        // A stale result for a user disabled after generation must not create a playlist
        // when the roster is unavailable: the per-result GetUserById fallback routes them
        // through disabled-user cleanup instead.
        var bobId = Guid.NewGuid();
        var bob = new Jellyfin.Database.Implementations.Entities.User("Bob", "default", "default") { Id = bobId };
        bob.SetPermission(Jellyfin.Database.Implementations.Enums.PermissionKind.IsDisabled, true);
        _userManagerMock.Setup(m => m.GetUsers()).Throws(new InvalidOperationException("db hiccup"));
        _userManagerMock.Setup(m => m.GetUserById(bobId)).Returns(bob);
        var stale = BuildFakePlaylist(RecommendationPlaylistService.BuildPlaylistName("Bob"));
        SetupPlaylistLookup(new[] { stale });

        var sut = CreateSut();
        var syncResult = await sut.UpdatePlaylistsForAllUsersAsync(
            new List<RecommendationResult> { CreateResult(bobId, "Bob", 3) },
            CancellationToken.None);

        Assert.Equal(0, syncResult.PlaylistsCreated);
        Assert.Equal(1, syncResult.OldPlaylistsRemoved);
        _playlistManagerMock.Verify(
            m => m.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()),
            Times.Never);
        _libraryManagerMock.Verify(
            m => m.DeleteItem(stale, It.IsAny<DeleteOptions>()),
            Times.Once);
    }

    [Fact]
    public async Task UpdatePlaylists_RosterUnavailable_UnknownUser_SkipsResult()
    {
        // When the roster is unavailable and the user no longer resolves, the result is
        // skipped instead of creating a playlist for a potentially deleted user.
        var ghostId = Guid.NewGuid();
        _userManagerMock.Setup(m => m.GetUsers()).Returns((IEnumerable<Jellyfin.Database.Implementations.Entities.User>)null!);
        _userManagerMock.Setup(m => m.GetUserById(ghostId)).Returns((Jellyfin.Database.Implementations.Entities.User?)null);
        SetupPlaylistQuery();

        var sut = CreateSut();
        var syncResult = await sut.UpdatePlaylistsForAllUsersAsync(
            new List<RecommendationResult> { CreateResult(ghostId, "Ghost", 2) },
            CancellationToken.None);

        Assert.Equal(0, syncResult.PlaylistsCreated);
        Assert.Equal(0, syncResult.PlaylistsFailed);
        _playlistManagerMock.Verify(
            m => m.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()),
            Times.Never);
    }

    [Fact]
    public async Task UpdatePlaylists_RosterUnavailable_LookupThrows_SkipsResult()
    {
        // A failing per-user lookup must skip the result without failing the sync or
        // creating a playlist that could belong to a disabled user.
        var aliceId = Guid.NewGuid();
        _userManagerMock.Setup(m => m.GetUsers()).Throws(new InvalidOperationException("db hiccup"));
        _userManagerMock.Setup(m => m.GetUserById(aliceId)).Throws(new InvalidOperationException("lookup hiccup"));
        SetupPlaylistQuery();

        var sut = CreateSut();
        var syncResult = await sut.UpdatePlaylistsForAllUsersAsync(
            new List<RecommendationResult> { CreateResult(aliceId, "Alice", 2) },
            CancellationToken.None);

        Assert.Equal(0, syncResult.PlaylistsCreated);
        Assert.Equal(0, syncResult.PlaylistsFailed);
        _playlistManagerMock.Verify(
            m => m.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()),
            Times.Never);
        _pluginLogMock.Verify(
            m => m.LogWarning(
                "PlaylistSync",
                It.Is<string>(s => s.Contains("user lookup failed", StringComparison.Ordinal)),
                It.IsAny<Exception?>(),
                It.IsAny<ILogger?>()),
            Times.Once);
    }
}
