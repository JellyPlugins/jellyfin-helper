using Jellyfin.Data.Enums;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Playlist;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Playlists;
using MediaBrowser.Model.Playlists;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Recommendation.Playlist;

/// <summary>
///     Exercises the resilient deletion path in RecommendationPlaylistService: when DeleteItem(DeleteFileLocation=true) throws (a drifted/orphaned on-disk folder), the service falls back to a DB-item delete and best-effort folder cleanup.
/// </summary>
public sealed class RecommendationPlaylistServiceDeletionFallbackTests : IDisposable
{
    private readonly Mock<IPlaylistManager> _playlistManagerMock = new();
    private readonly Mock<IUserManager> _userManagerMock = new();
    private readonly Mock<ILibraryManager> _libraryManagerMock = new();
    private readonly Mock<IPluginLogService> _pluginLogMock = new();
    private readonly Mock<ILogger<RecommendationPlaylistService>> _loggerMock = new();
    private readonly HashSet<Guid> _deletedItems = [];

    // Real playlists root the SUT treats as the safe base directory.
    private readonly string _playlistsRoot =
        Path.Join(Path.GetTempPath(), "opencode", "review86-native-fallback-" + Guid.NewGuid().ToString("N"));

    // A separate root used to model an out-of-root drifted path.
    private readonly string _outsideRoot =
        Path.Join(Path.GetTempPath(), "opencode", "review86-native-outside-" + Guid.NewGuid().ToString("N"));

    public RecommendationPlaylistServiceDeletionFallbackTests()
    {
        Directory.CreateDirectory(_playlistsRoot);
        Directory.CreateDirectory(_outsideRoot);
        _libraryManagerMock.Setup(manager => manager.DeleteItem(It.IsAny<BaseItem>(), It.Is<DeleteOptions>(options => !options.DeleteFileLocation)))
            .Callback<BaseItem, DeleteOptions>((item, _) => _deletedItems.Add(item.Id));
    }

    private RecommendationPlaylistService CreateSut() =>
        new(
            _playlistManagerMock.Object,
            _userManagerMock.Object,
            _libraryManagerMock.Object,
            _pluginLogMock.Object,
            _loggerMock.Object)
        {
            RecoveryDirectory = Path.Join(_playlistsRoot, "creation-recovery")
        };

    private void SetupUserManagerSingleUser(Guid userId, string username)
    {
        var user = new Jellyfin.Database.Implementations.Entities.User(username, "default", "default")
        {
            Id = userId
        };
        _userManagerMock.Setup(m => m.GetUsers()).Returns(new[] { user });
        _userManagerMock.Setup(m => m.GetUserById(userId)).Returns(user);
    }

    private void SetupPlaylistLookup(IEnumerable<BaseItem> playlists)
    {
        var list = playlists.Select(item => (Id: item.Id, Item: item)).ToList();
        _libraryManagerMock
            .Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q =>
                q.IncludeItemTypes != null &&
                q.IncludeItemTypes.Length == 1 &&
                q.IncludeItemTypes[0] == BaseItemKind.Playlist)))
            .Returns(() => list.Where(item => !_deletedItems.Contains(item.Id)).Select(item => item.Item).ToList());
    }

    private static MediaBrowser.Controller.Playlists.Playlist BuildManagedPlaylist(string userName, string path) =>
        new()
        {
            Id = Guid.NewGuid(),
            Name = RecommendationPlaylistService.BuildPlaylistName(userName),
            Path = path
        };

    private void SetupNativeDeletionIdentity(MediaBrowser.Controller.Playlists.Playlist playlist, Guid owner)
    {
        playlist.OwnerUserId = owner;
        playlist.ProviderIds[RecommendationPlaylistService.ManagedOwnerProviderKey] = owner.ToString("N");
        SetupRegisteredPlaylist(playlist);
    }

    private void SetupRegisteredPlaylist(BaseItem playlist)
    {
        var id = playlist.Id;
        _libraryManagerMock.Setup(manager => manager.GetItemById(id)).Returns(() => _deletedItems.Contains(id) ? null : playlist);
    }

    [Fact]
    public async Task AReturnedPlaylistWhoseOwnerChangedStillRetainsItsOriginalPendingRecoveryEvidence()
    {
        var originalOwner = Guid.NewGuid();
        var playlist = BuildManagedPlaylist("changed owner", string.Empty);
        playlist.OwnerUserId = Guid.NewGuid();
        var service = CreateSut();
        var journal = new PlaylistCreationJournal(service.RecoveryDirectory!);
        var attempt = journal.Begin(originalOwner, new HashSet<Guid>());
        journal.RecordReturned(originalOwner, attempt.Id, playlist.Id);
        SetupPlaylistLookup([playlist]);

        var result = await service.RemoveVerifiedForUninstallWithRetentionAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, result.Removed);
        Assert.NotNull(result.RetainedOwners);
        Assert.Contains(originalOwner, result.RetainedOwners);
        Assert.Equal(attempt.Id, new PlaylistCreationJournal(service.RecoveryDirectory!).Get(originalOwner)!.Id);
        _libraryManagerMock.Verify(value => value.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()), Times.Never);
    }

    [Fact]
    public async Task AMissingPlaylistFileCannotAuthorizeNativeDeletionOfItsMixedParentFolder()
    {
        var owner = Guid.NewGuid();
        var directory = Path.Join(_playlistsRoot, "mixed-folder");
        Directory.CreateDirectory(directory);
        var export = Path.Join(directory, "user-export.json");
        File.WriteAllText(export, "foreign original export");
        var playlist = BuildManagedPlaylist("Alice", Path.Join(directory, "missing-playlist.xml"));
        playlist.OwnerUserId = owner;
        playlist.ProviderIds[RecommendationPlaylistService.ManagedOwnerProviderKey] = owner.ToString("N");
        playlist.ProviderIds[RecommendationPlaylistService.CreationAttemptProviderKey] = Guid.NewGuid().ToString("N");
        SetupPlaylistLookup([playlist]);
        SetupRegisteredPlaylist(playlist);
        _playlistManagerMock.Setup(value => value.GetPlaylistsFolder(owner)).Returns(new Folder { Path = _playlistsRoot });

        var result = await CreateSut().RemoveVerifiedForUninstallWithRetentionAsync(TestContext.Current.CancellationToken);

        Assert.Equal(0, result.Removed);
        Assert.Contains(owner, result.RetainedOwners!);
        _libraryManagerMock.Verify(value => value.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()), Times.Never);
        Assert.Equal("foreign original export", File.ReadAllText(export));
    }

    [Fact]
    public async Task AnUnavailableRecoveryInventoryRetainsAllOwnersInsteadOfClaimingAnEmptyJournal()
    {
        var service = CreateSut();
        Directory.CreateDirectory(service.RecoveryDirectory!);
        var file = Path.Join(service.RecoveryDirectory!, Guid.NewGuid().ToString("N") + ".json");
        File.WriteAllText(file, "{}");
        SetupPlaylistLookup([]);
        var result = await service.RemoveVerifiedForUninstallWithRetentionAsync(TestContext.Current.CancellationToken);
        Assert.Equal(0, result.Removed);
        Assert.Null(result.RetainedOwners);
        Assert.Equal("{}", File.ReadAllText(file));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AVerifiedExclusivePlaylistFileCanBeRemovedWithoutDeletingItsSharedRoot(bool present)
    {
        var owner = Guid.NewGuid();
        var directory = Path.Join(_playlistsRoot, "exclusive-folder");
        Directory.CreateDirectory(directory);
        var path = Path.Join(directory, "playlist.xml");
        if (present) File.WriteAllText(path, "owned playlist");
        var playlist = BuildManagedPlaylist("Alice", path);
        playlist.OwnerUserId = owner;
        playlist.ProviderIds[RecommendationPlaylistService.ManagedOwnerProviderKey] = owner.ToString("N");
        playlist.ProviderIds[RecommendationPlaylistService.CreationAttemptProviderKey] = Guid.NewGuid().ToString("N");
        SetupPlaylistLookup([playlist]);
        SetupRegisteredPlaylist(playlist);
        _playlistManagerMock.Setup(value => value.GetPlaylistsFolder(owner)).Returns(new Folder { Path = _playlistsRoot });
        _libraryManagerMock.Setup(value => value.DeleteItem(playlist, It.IsAny<DeleteOptions>())).Callback(() => File.Delete(path));
        var result = await CreateSut().RemoveVerifiedForUninstallWithRetentionAsync(TestContext.Current.CancellationToken);
        Assert.Equal(1, result.Removed);
        Assert.Empty(result.RetainedOwners!);
        Assert.True(Directory.Exists(_playlistsRoot));
        Assert.False(File.Exists(path));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NativeUninstallRejectsMediaTargetsAndPlaylistRootItself(bool rootTarget)
    {
        var owner = Guid.NewGuid();
        var path = rootTarget ? _playlistsRoot : _outsideRoot;
        var playlist = BuildManagedPlaylist("Alice", path);
        playlist.OwnerUserId = owner;
        playlist.ProviderIds[RecommendationPlaylistService.ManagedOwnerProviderKey] = owner.ToString("N");
        playlist.ProviderIds[RecommendationPlaylistService.CreationAttemptProviderKey] = Guid.NewGuid().ToString("N");
        SetupPlaylistLookup([playlist]);
        SetupRegisteredPlaylist(playlist);
        _playlistManagerMock.Setup(value => value.GetPlaylistsFolder(owner)).Returns(new Folder { Path = _playlistsRoot });
        Assert.Equal(0, await CreateSut().RemoveVerifiedForUninstallAsync(TestContext.Current.CancellationToken));
        _libraryManagerMock.Verify(value => value.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()), Times.Never);
        Assert.True(Directory.Exists(path));
    }

    [Fact]
    public async Task NativeUninstallNeverHandsAForeignExportFolderToNativeDeletion()
    {
        var owner = Guid.NewGuid();
        var folder = Path.Join(_playlistsRoot, "owner-renamed-playlist");
        Directory.CreateDirectory(folder);
        var manual = Path.Join(folder, "user-export.json");
        File.WriteAllText(manual, "preserve");
        var playlist = BuildManagedPlaylist("Alice", folder);
        playlist.OwnerUserId = owner;
        playlist.ProviderIds[RecommendationPlaylistService.ManagedOwnerProviderKey] = owner.ToString("N");
        playlist.ProviderIds[RecommendationPlaylistService.CreationAttemptProviderKey] = Guid.NewGuid().ToString("N");
        SetupPlaylistLookup([playlist]);
        SetupRegisteredPlaylist(playlist);
        _playlistManagerMock.Setup(value => value.GetPlaylistsFolder(owner)).Returns(new Folder { Path = _playlistsRoot });
        _libraryManagerMock.Setup(value => value.DeleteItem(playlist, It.Is<DeleteOptions>(options => options.DeleteFileLocation))).Throws(new IOException("locked native file"));
        Assert.Equal(0, await CreateSut().RemoveVerifiedForUninstallAsync(TestContext.Current.CancellationToken));
        Assert.Equal("preserve", File.ReadAllText(manual));
        _libraryManagerMock.Verify(value => value.DeleteItem(playlist, It.IsAny<DeleteOptions>()), Times.Never);
    }

    [Fact]
    public async Task NativeUninstallDbFallbackDoesNotRunTheRecursiveFilesystemFallback()
    {
        var owner = Guid.NewGuid();
        var folder = Path.Join(_playlistsRoot, "verified-playlist");
        Directory.CreateDirectory(folder);
        var data = Path.Join(folder, "playlist.xml");
        File.WriteAllText(data, "owned native data");
        var playlist = BuildManagedPlaylist("Alice", folder);
        playlist.OwnerUserId = owner;
        playlist.ProviderIds[RecommendationPlaylistService.ManagedOwnerProviderKey] = owner.ToString("N");
        playlist.ProviderIds[RecommendationPlaylistService.CreationAttemptProviderKey] = Guid.NewGuid().ToString("N");
        SetupPlaylistLookup([playlist]);
        SetupRegisteredPlaylist(playlist);
        _playlistManagerMock.Setup(value => value.GetPlaylistsFolder(owner)).Returns(new Folder { Path = _playlistsRoot });
        _libraryManagerMock.Setup(value => value.DeleteItem(playlist, It.Is<DeleteOptions>(options => options.DeleteFileLocation))).Throws(new IOException("locked native file"));
        Assert.Equal(1, await CreateSut().RemoveVerifiedForUninstallAsync(TestContext.Current.CancellationToken));
        Assert.True(File.Exists(data));
        _libraryManagerMock.Verify(value => value.DeleteItem(playlist, It.Is<DeleteOptions>(options => !options.DeleteFileLocation)), Times.Once);
    }

    [Fact]
    public async Task NativeUninstallRetainsUnreadablePublicationProofButContinuesOtherVerifiedPlaylists()
    {
        var owner = Guid.NewGuid();
        var bad = BuildManagedPlaylist("Alice", string.Empty);
        var good = BuildManagedPlaylist("Alice", string.Empty);
        foreach (var playlist in new[] { bad, good })
        {
            playlist.OwnerUserId = owner;
            playlist.ProviderIds[RecommendationPlaylistService.ManagedOwnerProviderKey] = owner.ToString("N");
            playlist.ProviderIds[RecommendationPlaylistService.CreationAttemptProviderKey] = Guid.NewGuid().ToString("N");
        }

        bad.ProviderIds[PlaylistPublicationProof.ProviderKey] = "not-json";
        SetupPlaylistLookup([bad, good]);
        SetupRegisteredPlaylist(good);
        Assert.Equal(1, await CreateSut().RemoveVerifiedForUninstallAsync(TestContext.Current.CancellationToken));
        _libraryManagerMock.Verify(value => value.DeleteItem(bad, It.IsAny<DeleteOptions>()), Times.Never);
        _libraryManagerMock.Verify(value => value.DeleteItem(good, It.IsAny<DeleteOptions>()), Times.Once);
    }

    [Fact]
    public async Task RemoveAllRecommendationPlaylists_FirstDeleteThrows_FallsBackToDbDeleteAndRemovesOrphanFolder()
    {
        var userId = Guid.NewGuid();
        SetupUserManagerSingleUser(userId, "Alice");

        // Real folder strictly inside the playlists root - the recursive delete must run.
        var folder = Path.Join(_playlistsRoot, "Recommended for Alice");
        Directory.CreateDirectory(folder);
        await File.WriteAllTextAsync(Path.Join(folder, "playlist.xml"), "native owned artifact", TestContext.Current.CancellationToken);
        var managed = BuildManagedPlaylist("Alice", folder);
        SetupNativeDeletionIdentity(managed, userId);
        SetupPlaylistLookup(new BaseItem[] { managed });
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.Is<InternalItemsQuery>(query => query.User == null))).Returns([]);

        _playlistManagerMock
            .Setup(m => m.GetPlaylistsFolder())
            .Returns(new Folder { Path = _playlistsRoot });

        // First DeleteItem (file location) throws; the DB-item fallback (false) succeeds.
        _libraryManagerMock
            .Setup(m => m.DeleteItem(managed, It.Is<DeleteOptions>(o => o.DeleteFileLocation)))
            .Throws(new InvalidOperationException("on-disk folder path drifted"));

        var sut = CreateSut();
        var removed = await sut.RemoveAllRecommendationPlaylistsAsync(CancellationToken.None);

        // The DB fallback succeeded, so the playlist still counts as removed.
        Assert.Equal(1, removed);
        _libraryManagerMock.Verify(
            m => m.DeleteItem(managed, It.Is<DeleteOptions>(o => o.DeleteFileLocation)), Times.Once);
        _libraryManagerMock.Verify(
            m => m.DeleteItem(managed, It.Is<DeleteOptions>(o => !o.DeleteFileLocation)), Times.Once);
        // Orphan folder inside the safe root was recursively deleted by our fallback.
        Assert.False(Directory.Exists(folder));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyRemovalRetainsItsItemWhenTheNativeDefinitionCannotBeSafelyRemoved(bool filePath)
    {
        var owner = Guid.NewGuid();
        SetupUserManagerSingleUser(owner, "Alice");
        var folder = Path.Join(_playlistsRoot, "legacy");
        Directory.CreateDirectory(folder);
        var definition = Path.Join(folder, "playlist.xml");
        await File.WriteAllTextAsync(definition, "original legacy playlist", TestContext.Current.CancellationToken);
        var playlist = BuildManagedPlaylist("Alice", filePath ? definition : folder);
        playlist.OwnerUserId = owner;
        SetupPlaylistLookup([playlist]);
        SetupRegisteredPlaylist(playlist);
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.Is<InternalItemsQuery>(query => query.User == null))).Returns([]);
        _playlistManagerMock.Setup(manager => manager.GetPlaylistsFolder()).Returns(new Folder { Path = _playlistsRoot });

        Assert.Equal(0, await CreateSut().RemoveAllRecommendationPlaylistsAsync(TestContext.Current.CancellationToken));
        Assert.Equal("original legacy playlist", await File.ReadAllTextAsync(definition, TestContext.Current.CancellationToken));
        Assert.Same(playlist, _libraryManagerMock.Object.GetItemById(playlist.Id));
        Assert.Empty(_deletedItems);
        _libraryManagerMock.Verify(manager => manager.DeleteItem(It.IsAny<BaseItem>(), It.IsAny<DeleteOptions>()), Times.Never);
    }

    [Theory]
    [InlineData("unchanged")]
    [InlineData("owner")]
    [InlineData("path")]
    [InlineData("marker")]
    [InlineData("replacement")]
    public async Task DetachedPlaylistQueryBindsTheCurrentItemWithoutBorrowingLaterOwnership(string change)
    {
        var owner = Guid.NewGuid();
        SetupUserManagerSingleUser(owner, "Alice");
        var folder = Path.Join(_playlistsRoot, "native-query-copy");
        Directory.CreateDirectory(folder);
        var definition = Path.Join(folder, "playlist.xml");
        await File.WriteAllTextAsync(definition, "owned native playlist", TestContext.Current.CancellationToken);
        var live = BuildManagedPlaylist("Alice", folder);
        SetupNativeDeletionIdentity(live, owner);
        live.ProviderIds[RecommendationPlaylistService.CreationAttemptProviderKey] = Guid.NewGuid().ToString("N");
        var snapshot = new MediaBrowser.Controller.Playlists.Playlist
        {
            Id = live.Id, OwnerUserId = owner, Name = live.Name, Path = folder, ProviderIds = new(live.ProviderIds)
        };
        Assert.NotSame(snapshot, live);
        SetupPlaylistLookup([snapshot]);
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.Is<InternalItemsQuery>(query => query.User == null))).Returns([]);
        BaseItem? current = live;
        _libraryManagerMock.Setup(manager => manager.GetItemById(live.Id)).Returns(() => current);
        var changed = false;
        _playlistManagerMock.Setup(manager => manager.GetPlaylistsFolder(owner)).Returns(() =>
        {
            if (!changed && change != "unchanged")
            {
                changed = true;
                current = ChangeAfterDbRemoval(change, live, folder, string.Empty) ?? live;
            }

            return new Folder { Path = _playlistsRoot };
        });
        _libraryManagerMock.Setup(manager => manager.DeleteItem(It.Is<BaseItem>(item => ReferenceEquals(item, live)), It.Is<DeleteOptions>(options => options.DeleteFileLocation)))
            .Callback(() =>
            {
                Directory.Delete(folder, recursive: true);
                _deletedItems.Add(live.Id);
                current = null;
            });

        var removed = await CreateSut().RemoveAllRecommendationPlaylistsAsync(TestContext.Current.CancellationToken);
        Assert.Equal(change == "unchanged" ? 1 : 0, removed);
        Assert.Equal(change != "unchanged", File.Exists(definition));
        _libraryManagerMock.Verify(manager => manager.DeleteItem(It.Is<BaseItem>(item => ReferenceEquals(item, live)), It.Is<DeleteOptions>(options => options.DeleteFileLocation)), change == "unchanged" ? Times.Once() : Times.Never());
        _libraryManagerMock.Verify(manager => manager.DeleteItem(It.Is<BaseItem>(item => ReferenceEquals(item, snapshot)), It.IsAny<DeleteOptions>()), Times.Never);
        _libraryManagerMock.Verify(manager => manager.DeleteItem(It.IsAny<BaseItem>(), It.Is<DeleteOptions>(options => !options.DeleteFileLocation)), Times.Never);
        if (change != "unchanged") Assert.Equal("owned native playlist", await File.ReadAllTextAsync(definition, TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task DbFallbackDoesNotReportPermanentRemovalWhenItsNativeDefinitionSurvives()
    {
        var owner = Guid.NewGuid();
        SetupUserManagerSingleUser(owner, "Alice");
        var folder = Path.Join(_playlistsRoot, "changed-during-delete");
        Directory.CreateDirectory(folder);
        var definition = Path.Join(folder, "playlist.xml");
        await File.WriteAllTextAsync(definition, "original definition", TestContext.Current.CancellationToken);
        var playlist = BuildManagedPlaylist("Alice", folder);
        SetupNativeDeletionIdentity(playlist, owner);
        SetupPlaylistLookup([playlist]);
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.Is<InternalItemsQuery>(query => query.User == null))).Returns([]);
        _playlistManagerMock.Setup(manager => manager.GetPlaylistsFolder()).Returns(new Folder { Path = _playlistsRoot });
        _libraryManagerMock.Setup(manager => manager.DeleteItem(playlist, It.Is<DeleteOptions>(options => options.DeleteFileLocation)))
            .Callback(() => WriteForeignPlaylistMedia(Path.Join(folder, "foreign.mkv")))
            .Throws(new IOException("native deletion failed"));

        Assert.Equal(0, await CreateSut().RemoveAllRecommendationPlaylistsAsync(TestContext.Current.CancellationToken));
        Assert.Equal("original definition", await File.ReadAllTextAsync(definition, TestContext.Current.CancellationToken));
        Assert.Equal("foreign media", await File.ReadAllTextAsync(Path.Join(folder, "foreign.mkv"), TestContext.Current.CancellationToken));
        _libraryManagerMock.Verify(manager => manager.DeleteItem(playlist, It.Is<DeleteOptions>(options => !options.DeleteFileLocation)), Times.Once);
    }

    private static void WriteForeignPlaylistMedia(string path)
        => File.WriteAllText(path, "foreign media");

    [Theory]
    [InlineData("mixed")]
    [InlineData("outside")]
    [InlineData("changed")]
    [InlineData("identity")]
    [InlineData("owner")]
    public async Task OrdinaryCleanupNeverDeletesUntrustedFileLocations(string location)
    {
        var owner = Guid.NewGuid();
        SetupUserManagerSingleUser(owner, "Alice");
        var folder = Path.Join(location == "outside" ? _outsideRoot : _playlistsRoot, "owned");
        Directory.CreateDirectory(folder);
        var sentinel = Path.Join(folder, location == "mixed" ? "movie.mkv" : "playlist.xml");
        await File.WriteAllTextAsync(sentinel, "preserve original", TestContext.Current.CancellationToken);
        var playlist = BuildManagedPlaylist("Alice", folder);
        var playlistId = playlist.Id;
        playlist.OwnerUserId = owner;
        playlist.ProviderIds[RecommendationPlaylistService.ManagedOwnerProviderKey] = owner.ToString("N");
        playlist.ProviderIds[RecommendationPlaylistService.CreationAttemptProviderKey] = Guid.NewGuid().ToString("N");
        SetupPlaylistLookup([playlist]);
        _libraryManagerMock.Setup(manager => manager.GetItemById(playlistId)).Returns(() =>
        {
            if (_deletedItems.Contains(playlist.Id)) return null;
            return location == "identity"
                ? new MediaBrowser.Controller.Playlists.Playlist { Id = playlist.Id, OwnerUserId = owner, Path = folder, ProviderIds = new(playlist.ProviderIds) }
                : playlist;
        });
        _playlistManagerMock.Setup(manager => manager.GetPlaylistsFolder()).Returns(new Folder { Path = _playlistsRoot });
        _playlistManagerMock.Setup(manager => manager.GetPlaylistsFolder(owner)).Returns(() =>
        {
            if (location == "changed") playlist.Path = _outsideRoot;
            if (location == "owner") playlist.OwnerUserId = Guid.NewGuid();
            return new Folder { Path = _playlistsRoot };
        });
        _libraryManagerMock.Setup(manager => manager.DeleteItem(It.Is<BaseItem>(item => item.Id == playlistId), It.Is<DeleteOptions>(options => options.DeleteFileLocation))).Throws(new IOException("native unavailable"));

        await CreateSut().RemoveAllRecommendationPlaylistsAsync(TestContext.Current.CancellationToken);

        _libraryManagerMock.Verify(manager => manager.DeleteItem(It.IsAny<BaseItem>(), It.Is<DeleteOptions>(options => options.DeleteFileLocation)), Times.Never);
        Assert.Equal("preserve original", await File.ReadAllTextAsync(sentinel, TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData("absent")]
    [InlineData("replacement")]
    [InlineData("owner")]
    [InlineData("id")]
    [InlineData("path")]
    [InlineData("marker")]
    [InlineData("attempt")]
    [InlineData("proof")]
    [InlineData("foreign-content")]
    [InlineData("reparse")]
    public async Task OrphanCleanupAfterDbRemovalAcceptsOnlyUnchangedExclusiveOriginal(string change)
    {
        var owner = Guid.NewGuid();
        SetupUserManagerSingleUser(owner, "Alice");
        var folder = Path.Join(_playlistsRoot, "original&'owned playlist'");
        Directory.CreateDirectory(folder);
        var artifact = Path.Join(folder, "playlist.xml");
        var foreign = Path.Join(_outsideRoot, "foreign-media.mkv");
        await File.WriteAllTextAsync(artifact, "owned original", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(foreign, "foreign original", TestContext.Current.CancellationToken);
        var playlist = BuildManagedPlaylist("Alice", folder);
        SetupNativeDeletionIdentity(playlist, owner);
        playlist.ProviderIds[RecommendationPlaylistService.CreationAttemptProviderKey] = Guid.NewGuid().ToString("N");
        var id = playlist.Id;
        BaseItem? replacement = null;
        SetupPlaylistLookup([playlist]);
        _libraryManagerMock.Setup(manager => manager.GetItemById(id)).Returns(() => _deletedItems.Contains(id) ? replacement : playlist);
        _playlistManagerMock.Setup(manager => manager.GetPlaylistsFolder(owner)).Returns(new Folder { Path = _playlistsRoot });
        _libraryManagerMock.Setup(manager => manager.DeleteItem(playlist, It.Is<DeleteOptions>(options => options.DeleteFileLocation))).Throws(new IOException("native unavailable"));
        _libraryManagerMock.Setup(manager => manager.DeleteItem(playlist, It.Is<DeleteOptions>(options => !options.DeleteFileLocation))).Callback(() =>
        {
            _deletedItems.Add(id);
            replacement = ChangeAfterDbRemoval(change, playlist, folder, foreign);
        });
        try
        {
            // A retained native definition can be rediscovered; DB deletion alone is not completion.
            Assert.Equal(change == "absent" ? 1 : 0, await CreateSut().RemoveAllRecommendationPlaylistsAsync(TestContext.Current.CancellationToken));
            _libraryManagerMock.Verify(manager => manager.DeleteItem(playlist, It.Is<DeleteOptions>(options => options.DeleteFileLocation)), Times.Once);
            _libraryManagerMock.Verify(manager => manager.DeleteItem(playlist, It.Is<DeleteOptions>(options => !options.DeleteFileLocation)), Times.Once);
            Assert.Same(replacement, _libraryManagerMock.Object.GetItemById(id));
            Assert.Equal(change != "absent", Directory.Exists(folder));
            if (change != "absent") Assert.Equal("owned original", await File.ReadAllTextAsync(artifact, TestContext.Current.CancellationToken));
            Assert.Equal("foreign original", await File.ReadAllTextAsync(change == "foreign-content" ? Path.Join(folder, "movie.mkv") : foreign, TestContext.Current.CancellationToken));
        }
        finally
        {
            if (change == "reparse" && Directory.Exists(folder)) Directory.Delete(folder);
        }
    }

    private MediaBrowser.Controller.Playlists.Playlist? ChangeAfterDbRemoval(string change, MediaBrowser.Controller.Playlists.Playlist playlist, string folder, string foreign)
    {
        switch (change)
        {
            case "replacement":
                return new MediaBrowser.Controller.Playlists.Playlist { Id = playlist.Id, OwnerUserId = playlist.OwnerUserId, Path = folder, ProviderIds = new(playlist.ProviderIds) };
            case "owner":
                playlist.OwnerUserId = Guid.NewGuid();
                break;
            case "id":
                playlist.Id = Guid.NewGuid();
                break;
            case "path":
                playlist.Path = _outsideRoot;
                break;
            case "marker":
                playlist.ProviderIds[RecommendationPlaylistService.ManagedOwnerProviderKey] = Guid.NewGuid().ToString("N");
                break;
            case "attempt":
                playlist.ProviderIds[RecommendationPlaylistService.CreationAttemptProviderKey] = Guid.NewGuid().ToString("N");
                break;
            case "proof":
                playlist.ProviderIds[PlaylistPublicationProof.ProviderKey] = "changed receipt";
                break;
            case "foreign-content":
                File.Move(foreign, Path.Join(folder, "movie.mkv"));
                break;
            case "reparse":
                var target = Path.Join(_outsideRoot, "redirected&'owned playlist'");
                Directory.Move(folder, target);
                CreateDirectoryLink(folder, target);
                break;
        }

        return null;
    }

    private static void CreateDirectoryLink(string link, string target)
    {
        if (!OperatingSystem.IsWindows())
        {
            Directory.CreateSymbolicLink(link, target);
            return;
        }

        // Environment values are data, not shell syntax; junctions do not require symlink privileges.
        const string script = "$ErrorActionPreference = 'Stop'; New-Item -ItemType Junction -Path $env:JFH_JUNCTION_LINK -Target $env:JFH_JUNCTION_TARGET | Out-Null";
        var start = new System.Diagnostics.ProcessStartInfo("powershell.exe") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true };
        start.Environment["JFH_JUNCTION_LINK"] = link;
        start.Environment["JFH_JUNCTION_TARGET"] = target;
        foreach (var argument in new[] { "-NoProfile", "-NonInteractive", "-EncodedCommand", Convert.ToBase64String(System.Text.Encoding.Unicode.GetBytes(script)) }) start.ArgumentList.Add(argument);
        using var process = System.Diagnostics.Process.Start(start)!;
        var exited = process.WaitForExit(10000);
        if (!exited) process.Kill(entireProcessTree: true);
        Assert.True(exited);
        Assert.Equal(0, process.ExitCode);
        Assert.NotEqual((FileAttributes)0, File.GetAttributes(link) & FileAttributes.ReparsePoint);
        Assert.Equal(Path.GetFullPath(target), Directory.ResolveLinkTarget(link, returnFinalTarget: true)!.FullName);
    }

    [Theory]
    [InlineData("literal&no-spaces")]
    [InlineData("literal & 'quoted spaces'")]
    public void DirectoryJunctionUsesLiteralOwnedPaths(string name)
    {
        var link = Path.Join(_playlistsRoot, name);
        var target = Path.Join(_outsideRoot, name);
        Directory.CreateDirectory(target);
        var sentinel = Path.Join(target, "playlist.xml");
        File.WriteAllText(sentinel, "literal target");
        try
        {
            CreateDirectoryLink(link, target);
            Assert.Equal("literal target", File.ReadAllText(Path.Join(link, "playlist.xml")));
            Assert.Single(Directory.GetDirectories(_playlistsRoot));
        }
        finally
        {
            if (Directory.Exists(link)) Directory.Delete(link);
        }

        Assert.Equal("literal target", File.ReadAllText(sentinel));
    }

    [Fact]
    public async Task OrdinaryCleanupRejectsReparsePlaylistDirectoryWithoutTouchingItsTarget()
    {
        var owner = Guid.NewGuid();
        SetupUserManagerSingleUser(owner, "Alice");
        var target = Path.Join(_outsideRoot, "target&'literal'");
        var link = Path.Join(_playlistsRoot, "linked&'literal'");
        Directory.CreateDirectory(target);
        var sentinel = Path.Join(target, "playlist.xml");
        await File.WriteAllTextAsync(sentinel, "intact target", TestContext.Current.CancellationToken);
        CreateDirectoryLink(link, target);
        try
        {
            var playlist = BuildManagedPlaylist("Alice", link);
            SetupNativeDeletionIdentity(playlist, owner);
            SetupPlaylistLookup([playlist]);
            _playlistManagerMock.Setup(manager => manager.GetPlaylistsFolder(owner)).Returns(new Folder { Path = _playlistsRoot });
            await CreateSut().RemoveAllRecommendationPlaylistsAsync(TestContext.Current.CancellationToken);
            _libraryManagerMock.Verify(manager => manager.DeleteItem(playlist, It.Is<DeleteOptions>(options => options.DeleteFileLocation)), Times.Never);
            Assert.Equal("intact target", await File.ReadAllTextAsync(sentinel, TestContext.Current.CancellationToken));
        }
        finally
        {
            if (Directory.Exists(link)) Directory.Delete(link);
        }
    }

    [Fact]
    public async Task RemoveAllRecommendationPlaylists_FallbackFolderOutsideRoot_SkipsRecursiveDeleteButStillCounts()
    {
        var userId = Guid.NewGuid();
        SetupUserManagerSingleUser(userId, "Alice");

        // A real folder OUTSIDE the playlists root: fallback must not touch it.
        var folder = Path.Join(_outsideRoot, "Recommended for Alice");
        Directory.CreateDirectory(folder);
        var managed = BuildManagedPlaylist("Alice", folder);
        SetupPlaylistLookup(new BaseItem[] { managed });

        _playlistManagerMock
            .Setup(m => m.GetPlaylistsFolder())
            .Returns(new Folder { Path = _playlistsRoot });

        _libraryManagerMock
            .Setup(m => m.DeleteItem(managed, It.Is<DeleteOptions>(o => o.DeleteFileLocation)))
            .Throws(new InvalidOperationException("drifted path"));

        var sut = CreateSut();
        var removed = await sut.RemoveAllRecommendationPlaylistsAsync(CancellationToken.None);

        // DB item removed so it can't be re-imported - counts as removed.
        Assert.Equal(1, removed);
        // The out-of-root folder is rejected by IsSafePath and must survive on disk.
        Assert.True(Directory.Exists(folder));
        _pluginLogMock.Verify(
            m => m.LogWarning(
                "PlaylistSync",
                It.Is<string>(s => s.Contains("Skipped recursive delete", StringComparison.Ordinal)),
                It.IsAny<Exception?>(),
                It.IsAny<ILogger?>()),
            Times.Once);
    }

    [Fact]
    public async Task RemoveAllRecommendationPlaylists_BothDeletesThrow_NotCountedAndWarns()
    {
        var userId = Guid.NewGuid();
        SetupUserManagerSingleUser(userId, "Alice");

        var folder = Path.Join(_playlistsRoot, "Recommended for Alice");
        Directory.CreateDirectory(folder);
        var managed = BuildManagedPlaylist("Alice", folder);
        SetupNativeDeletionIdentity(managed, userId);
        SetupPlaylistLookup(new BaseItem[] { managed });
        _libraryManagerMock.Setup(manager => manager.GetItemList(It.Is<InternalItemsQuery>(query => query.User == null))).Returns([]);

        _playlistManagerMock
            .Setup(m => m.GetPlaylistsFolder())
            .Returns(new Folder { Path = _playlistsRoot });

        // Both the file-location delete and the DB-item fallback throw non-fatal.
        _libraryManagerMock
            .Setup(m => m.DeleteItem(managed, It.Is<DeleteOptions>(o => o.DeleteFileLocation)))
            .Throws(new InvalidOperationException("file delete failed"));
        _libraryManagerMock
            .Setup(m => m.DeleteItem(managed, It.Is<DeleteOptions>(o => !o.DeleteFileLocation)))
            .Throws(new InvalidOperationException("db delete failed"));

        var sut = CreateSut();
        var removed = await sut.RemoveAllRecommendationPlaylistsAsync(CancellationToken.None);

        // Neither delete succeeded, so the playlist must NOT count as removed.
        Assert.Equal(0, removed);
        _libraryManagerMock.Verify(
            m => m.DeleteItem(managed, It.Is<DeleteOptions>(o => o.DeleteFileLocation)), Times.Once);
        _libraryManagerMock.Verify(
            m => m.DeleteItem(managed, It.Is<DeleteOptions>(o => !o.DeleteFileLocation)), Times.Once);
        _pluginLogMock.Verify(
            m => m.LogWarning(
                "PlaylistSync",
                It.Is<string>(s => s.Contains("Failed to remove playlist", StringComparison.Ordinal)),
                It.IsAny<Exception?>(),
                It.IsAny<ILogger?>()),
            Times.Once);
    }

    [Fact]
    public async Task UpdatePlaylists_InnerOperationCanceled_PropagatesWithoutCountingFailure()
    {
        // Non-cancelled token passes the top-of-loop guard; the OCE originates inside the
        // try body (CreatePlaylist) and must be re-thrown, not swallowed as a failure.
        var userId = Guid.NewGuid();
        SetupUserManagerSingleUser(userId, "Alice");
        var result = new RecommendationResult
        {
            UserId = userId,
            UserName = "Alice",
            Recommendations = new System.Collections.ObjectModel.Collection<RecommendedItem>
            {
                new() { ItemId = Guid.NewGuid(), Name = "Movie", ItemType = "Movie", Score = 0.9 }
            }
        };

        SetupPlaylistLookup(Array.Empty<BaseItem>());
        _playlistManagerMock
            .Setup(m => m.CreatePlaylist(It.IsAny<PlaylistCreationRequest>()))
            .ThrowsAsync(new OperationCanceledException());

        var sut = CreateSut();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            sut.UpdatePlaylistsForAllUsersAsync(new List<RecommendationResult> { result }, CancellationToken.None));

        // The OCE catch rethrows before the generic non-fatal handler runs.
        _pluginLogMock.Verify(
            m => m.LogWarning(
                "PlaylistSync",
                It.Is<string>(s => s.Contains("Failed to sync playlist", StringComparison.Ordinal)),
                It.IsAny<Exception?>(),
                It.IsAny<ILogger?>()),
            Times.Never);
    }

    [Fact]
    public async Task RemoveAllRecommendationPlaylists_InnerOperationCanceled_Propagates()
    {
        // Non-cancelled token; the per-user playlist lookup raises OCE from inside the try,
        // which must reach the method's OCE catch and rethrow rather than be swallowed.
        var userId = Guid.NewGuid();
        SetupUserManagerSingleUser(userId, "Alice");

        _libraryManagerMock
            .Setup(m => m.GetItemList(It.Is<InternalItemsQuery>(q =>
                q.IncludeItemTypes != null &&
                q.IncludeItemTypes.Length == 1 &&
                q.IncludeItemTypes[0] == BaseItemKind.Playlist)))
            .Throws(new OperationCanceledException());

        var sut = CreateSut();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            sut.RemoveAllRecommendationPlaylistsAsync(CancellationToken.None));

        _pluginLogMock.Verify(
            m => m.LogWarning(
                "PlaylistSync",
                It.Is<string>(s => s.Contains("Failed to remove playlists for user", StringComparison.Ordinal)),
                It.IsAny<Exception?>(),
                It.IsAny<ILogger?>()),
            Times.Never);
    }

    [Fact]
    public async Task RemoveAllRecommendationPlaylists_PerPlaylistDeleteCanceled_PropagatesAndSkipsFallback()
    {
        // Cancellation raised by the file-location DeleteItem must surface as OCE, not be
        // absorbed by the non-fatal fallback: cancelling a delete is not "the folder drifted".
        var userId = Guid.NewGuid();
        SetupUserManagerSingleUser(userId, "Alice");

        var folder = Path.Join(_playlistsRoot, "Recommended for Alice");
        Directory.CreateDirectory(folder);
        var managed = BuildManagedPlaylist("Alice", folder);
        SetupNativeDeletionIdentity(managed, userId);
        SetupPlaylistLookup(new BaseItem[] { managed });

        _playlistManagerMock
            .Setup(m => m.GetPlaylistsFolder())
            .Returns(new Folder { Path = _playlistsRoot });

        _libraryManagerMock
            .Setup(m => m.DeleteItem(managed, It.Is<DeleteOptions>(o => o.DeleteFileLocation)))
            .Throws(new OperationCanceledException());

        var sut = CreateSut();

        await Assert.ThrowsAsync<OperationCanceledException>(() =>
            sut.RemoveAllRecommendationPlaylistsAsync(CancellationToken.None));

        // Fallback DB-item delete must never run once cancellation is in flight.
        _libraryManagerMock.Verify(
            m => m.DeleteItem(managed, It.Is<DeleteOptions>(o => !o.DeleteFileLocation)), Times.Never);
        // No fallback log lines: neither the DB-fallback success nor the per-playlist failure warning.
        _pluginLogMock.Verify(
            m => m.LogInfo(
                "PlaylistSync",
                It.Is<string>(s => s.Contains("via DB-item fallback", StringComparison.Ordinal)),
                It.IsAny<ILogger?>()),
            Times.Never);
        _pluginLogMock.Verify(
            m => m.LogWarning(
                "PlaylistSync",
                It.Is<string>(s => s.Contains("Failed to remove playlist", StringComparison.Ordinal)),
                It.IsAny<Exception?>(),
                It.IsAny<ILogger?>()),
            Times.Never);
    }

    public void Dispose()
    {
        if (Directory.Exists(_playlistsRoot))
        {
            Directory.Delete(_playlistsRoot, recursive: true);
        }

        if (Directory.Exists(_outsideRoot))
        {
            Directory.Delete(_outsideRoot, recursive: true);
        }
    }
}
