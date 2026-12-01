using System.IO.Abstractions.TestingHelpers;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Playlist;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Recommendation.Playlist;

/// <summary>Publication-only, time-based repeats; no watches, labels, virtual ownership or user leakage.</summary>
public sealed class PlaylistExposureHistoryTests
{
    private static readonly Guid Owner = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly PlaylistExposureHistory.Title First = new(Guid.Parse("00000001-0000-0000-0000-000000000000"), 11, false);
    private static readonly DateTime Start = new(2026, 12, 1, 12, 0, 0, DateTimeKind.Utc);

    [Theory]
    [InlineData(0, .30)]
    [InlineData(7, .175)]
    [InlineData(14, .05)]
    [InlineData(28, .025)]
    [InlineData(91, 0)]
    public void FourteenDayRepeatUtilityDecaysThenAllowsAMildReturnWithoutPermanentExclusion(int days, double expected)
    {
        var clock = new Clock(Start);
        var history = new PlaylistExposureHistory { Clock = clock };
        Assert.Equal(0, history.CapturePenalties(Owner, [First])[First.LibraryId]);
        history.RecordPublished(Owner, Guid.NewGuid(), [First]);
        clock.Now = Start.AddDays(days);
        Assert.Equal(expected, history.CapturePenalties(Owner, [First])[First.LibraryId], 12);
    }

    [Fact]
    public void SamePlaylistRetriesCannotRenewExposureButANewPublicationCan()
    {
        var clock = new Clock(Start);
        var history = new PlaylistExposureHistory { Clock = clock };
        var playlist = Guid.NewGuid();
        history.RecordPublished(Owner, playlist, [First]);
        clock.Now = Start.AddDays(7);
        history.RecordPublished(Owner, playlist, [First]);
        Assert.Equal(.175, history.CapturePenalties(Owner, [First])[First.LibraryId], 12);
        history.RecordPublished(Owner, Guid.NewGuid(), [First], Start.AddDays(-1));
        Assert.Equal(.175, history.CapturePenalties(Owner, [First])[First.LibraryId], 12);
        history.RecordPublished(Owner, Guid.NewGuid(), [First]);
        Assert.Equal(.30, history.CapturePenalties(Owner, [First])[First.LibraryId], 12);
    }

    [Fact]
    public void CurrentProviderCorrectionsAndCopiesShareExposureButMovieTvAndUsersNeverDo()
    {
        var history = new PlaylistExposureHistory { Clock = new Clock(Start) };
        history.RecordPublished(Owner, Guid.NewGuid(), [First with { TmdbId = 0 }]);
        var corrected = First with { TmdbId = 12 };
        var duplicate = new PlaylistExposureHistory.Title(Guid.NewGuid(), 12, false);
        var staleProvider = new PlaylistExposureHistory.Title(Guid.NewGuid(), 11, false);
        var television = new PlaylistExposureHistory.Title(Guid.NewGuid(), 12, true);
        var penalties = history.CapturePenalties(Owner, [corrected, duplicate, staleProvider, television]);
        Assert.Equal(.30, penalties[corrected.LibraryId]);
        Assert.Equal(.30, penalties[duplicate.LibraryId]);
        Assert.Equal(0, penalties[staleProvider.LibraryId]);
        Assert.Equal(0, penalties[television.LibraryId]);
        Assert.Equal(0, history.CapturePenalties(Guid.NewGuid(), [corrected])[corrected.LibraryId]);
    }

    [Fact]
    public void RestartKeepsPublicationTimeRatherThanTreatingReloadAsANewExposure()
    {
        var files = new MockFileSystem();
        var directory = DirectoryPath;
        var clock = new Clock(Start);
        var history = new PlaylistExposureHistory(directory, files, files.File.WriteAllText) { Clock = clock };
        history.RecordPublished(Owner, Guid.NewGuid(), [First]);
        clock.Now = Start.AddDays(14);
        var restarted = new PlaylistExposureHistory(directory, files, files.File.WriteAllText) { Clock = clock };
        Assert.Equal(.05, restarted.CapturePenalties(Owner, [First])[First.LibraryId], 12);
        Assert.False(files.File.Exists(OwnerPath + ".pending"));
        Assert.True(files.File.Exists(OwnerPath + ".required"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AtomicWriteFailuresRetainExactPublicationAndRecoverFromDurablePendingState(bool afterWrite)
    {
        var files = new MockFileSystem();
        var clock = new Clock(Start);
        var fails = true;
        var dataWrites = 0;
        var history = new PlaylistExposureHistory(DirectoryPath, files, (path, text) =>
        {
            if (path == OwnerPath)
            {
                dataWrites++;
                if (fails)
                {
                    fails = false;
                    if (afterWrite) files.File.WriteAllText(path, text);
                    throw new IOException("exposure publication unavailable");
                }
            }

            files.File.WriteAllText(path, text);
        }) { Clock = clock };
        Assert.Throws<IOException>(() => history.RecordPublished(Owner, Guid.NewGuid(), [First]));
        Assert.True(files.File.Exists(OwnerPath + ".pending"));
        clock.Now = Start.AddDays(7);
        Assert.Equal(.175, history.CapturePenalties(Owner, [First])[First.LibraryId], 12);
        Assert.Equal(afterWrite ? 1 : 2, dataWrites);
        Assert.False(files.File.Exists(OwnerPath + ".pending"));
        Assert.Equal(.175, new PlaylistExposureHistory(DirectoryPath, files, files.File.WriteAllText) { Clock = clock }.CapturePenalties(Owner, [First])[First.LibraryId], 12);
    }

    [Fact]
    public void AProcessRestartCanPublishTheCompletePendingHistoryWithoutLosingItsPreviousTitles()
    {
        var files = new MockFileSystem();
        var clock = new Clock(Start);
        new PlaylistExposureHistory(DirectoryPath, files, files.File.WriteAllText) { Clock = clock }.RecordPublished(Owner, Guid.NewGuid(), [First]);
        var before = files.File.ReadAllText(OwnerPath);
        var second = new PlaylistExposureHistory.Title(Guid.NewGuid(), 12, false);
        var failing = new PlaylistExposureHistory(DirectoryPath, files, (path, text) =>
        {
            if (path == OwnerPath) throw new IOException("main write unavailable");
            files.File.WriteAllText(path, text);
        }) { Clock = clock };
        Assert.Throws<IOException>(() => failing.RecordPublished(Owner, Guid.NewGuid(), [second]));
        Assert.Equal(before, files.File.ReadAllText(OwnerPath));
        var restarted = new PlaylistExposureHistory(DirectoryPath, files, files.File.WriteAllText) { Clock = clock };
        var penalties = restarted.CapturePenalties(Owner, [First, second]);
        Assert.Equal(.30, penalties[First.LibraryId]);
        Assert.Equal(.30, penalties[second.LibraryId]);
    }

    [Fact]
    public void MissingOrChangedCommittedHistoryCannotBecomeFreshUnseenData()
    {
        var files = new MockFileSystem();
        var history = new PlaylistExposureHistory(DirectoryPath, files, files.File.WriteAllText) { Clock = new Clock(Start) };
        history.RecordPublished(Owner, Guid.NewGuid(), [First]);
        var before = files.File.ReadAllText(OwnerPath);
        files.File.Delete(OwnerPath);
        Assert.Throws<IOException>(() => history.CapturePenalties(Owner, [First]));
        Assert.Throws<IOException>(() => new PlaylistExposureHistory(DirectoryPath, files, files.File.WriteAllText) { Clock = new Clock(Start) }.CapturePenalties(Owner, [First]));
        files.File.WriteAllText(OwnerPath, before);
        var node = JsonNode.Parse(before)!;
        node["Checksum"] = "damaged";
        files.File.WriteAllText(OwnerPath, node.ToJsonString());
        Assert.Throws<IOException>(() => history.RecordPublished(Owner, Guid.NewGuid(), [First]));
        Assert.Equal(node.ToJsonString(), files.File.ReadAllText(OwnerPath));
    }

    [Fact]
    public void FirstLoadRecoveryUsesTheRealPublicationBoundaryNotTheReadTime()
    {
        var clock = new Clock(Start.AddDays(14));
        var history = new PlaylistExposureHistory { Clock = clock, RecoverPublished = _ => [new(Guid.NewGuid(), Start, [First])] };
        Assert.Equal(.05, history.CapturePenalties(Owner, [First])[First.LibraryId], 12);
    }

    [Fact]
    public void EntryCapacityEvictsOldestPublicationOnlyAndInactiveCleanupRechecksAReenabledOwner()
    {
        var files = new MockFileSystem();
        var clock = new Clock(Start);
        var history = new PlaylistExposureHistory(DirectoryPath, files, files.File.WriteAllText, maximumEntries: 1) { Clock = clock };
        history.RecordPublished(Owner, Guid.NewGuid(), [First]);
        var second = new PlaylistExposureHistory.Title(Guid.NewGuid(), 12, false);
        clock.Now = Start.AddDays(1);
        history.RecordPublished(Owner, Guid.NewGuid(), [second]);
        var penalties = history.CapturePenalties(Owner, [First, second]);
        Assert.Equal(0, penalties[First.LibraryId]);
        Assert.Equal(.30, penalties[second.LibraryId]);
        Assert.Equal(0, history.PruneInactive(new HashSet<Guid>(), _ => false));
        Assert.True(files.File.Exists(OwnerPath));
        Assert.Equal(1, history.PruneInactive(new HashSet<Guid>(), _ => true));
        Assert.False(files.File.Exists(OwnerPath));
        Assert.False(files.File.Exists(OwnerPath + ".required"));
    }

    [Fact]
    public void InvalidPathsOwnersAndPublicationsCannotDisablePersistenceOrCreateExposure()
    {
        Assert.Throws<ArgumentException>(() => new PlaylistExposureHistory("relative"));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PlaylistExposureHistory(maximumEntries: 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => new PlaylistExposureHistory(maximumBytes: 0));
        var history = new PlaylistExposureHistory { Clock = new Clock(Start) };
        Assert.Throws<ArgumentException>(() => history.CapturePenalties(Guid.Empty, [First]));
        Assert.Throws<ArgumentException>(() => history.RecordPublished(Owner, Guid.Empty, [First]));
        Assert.Throws<ArgumentException>(() => history.RecordPublished(Owner, Guid.NewGuid(), [First with { LibraryId = Guid.Empty }]));
        Assert.Throws<ArgumentException>(() => history.RecordPublished(Owner, Guid.NewGuid(), [First], Start.AddDays(1)));
    }

    private static string DirectoryPath => Path.GetFullPath(Path.Join(Path.GetTempPath(), "playlist-exposure-tests"));
    private static string OwnerPath => Path.Join(DirectoryPath, Owner.ToString("N") + ".json");

    private sealed class Clock(DateTime now) : TimeProvider
    {
        internal DateTime Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => new(Now);
    }
}
