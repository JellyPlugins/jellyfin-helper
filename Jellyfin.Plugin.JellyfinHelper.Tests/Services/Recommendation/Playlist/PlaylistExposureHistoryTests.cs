using System.IO.Abstractions.TestingHelpers;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Playlist;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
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
        history.RecordPublished(Owner, Guid.NewGuid(), [First]);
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

    [Fact]
    public void ABackwardClockCorrectionKeepsCommittedPublicationTimeAndDoesNotBlockReads()
    {
        var files = new MockFileSystem();
        var clock = new Clock(Start);
        var history = new PlaylistExposureHistory(DirectoryPath, files, files.File.WriteAllText) { Clock = clock };
        history.RecordPublished(Owner, Guid.NewGuid(), [First]);
        var before = files.File.ReadAllText(OwnerPath);
        clock.Now = Start.AddMinutes(-5);
        Assert.Equal(.30, history.CapturePenalties(Owner, [First])[First.LibraryId]);
        var restarted = new PlaylistExposureHistory(DirectoryPath, files, files.File.WriteAllText) { Clock = clock };
        Assert.Equal(.30, restarted.CapturePenalties(Owner, [First])[First.LibraryId]);
        Assert.Equal(before, files.File.ReadAllText(OwnerPath));
        Assert.Throws<ArgumentException>(() => restarted.RecordPublished(Owner, Guid.NewGuid(), [First], Start.AddMinutes(1)));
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
    public void LegacyExposureChecksumsCannotAuthorizeUnprotectedPredictionSnapshots()
    {
        var files = new MockFileSystem();
        files.Directory.CreateDirectory(DirectoryPath);
        var entries = new Dictionary<Guid, object> { [First.LibraryId] = new { Item = First, PublishedAtUtc = Start, Playlist = Guid.NewGuid() } };
        var checksum = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(entries.OrderBy(pair => pair.Key)))));
        var legacy = JsonSerializer.Serialize(new { Version = 1, Owner, Checksum = checksum, Entries = entries, PreviousChecksum = (string?)null });
        files.File.WriteAllText(OwnerPath, legacy);
        var history = new PlaylistExposureHistory(DirectoryPath, files, files.File.WriteAllText) { Clock = new Clock(Start) };
        Assert.Equal(.30, history.CapturePenalties(Owner, [First])[First.LibraryId]);
        Assert.Null(history.LastPublishedSelection(Owner));
        var node = JsonNode.Parse(legacy)!;
        node["Selection"] = JsonSerializer.SerializeToNode(new RecommendationResult { UserId = Owner, GeneratedAt = Start, Recommendations = [new() { ItemId = First.LibraryId, Score = .9 }] });
        files.File.WriteAllText(OwnerPath, node.ToJsonString());
        Assert.Throws<IOException>(() => new PlaylistExposureHistory(DirectoryPath, files, files.File.WriteAllText).LastPublishedSelection(Owner));
        Assert.Equal(node.ToJsonString(), files.File.ReadAllText(OwnerPath));
    }

    [Fact]
    public void ActualPredictionSnapshotsSurviveRestartDetachedAndChecksumProtected()
    {
        var files = new MockFileSystem();
        var clock = new Clock(Start);
        var features = new CandidateFeatures { FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion, GenreSimilarity = .8, HasRatingMetadata = false, ContentFitSupport = .7 };
        var item = new RecommendedItem { ItemId = First.LibraryId, ItemType = "Movie", TmdbId = First.TmdbId, Score = .84, ScoringFeatures = features };
        var selection = new RecommendationResult { UserId = Owner, GeneratedAt = Start.AddMinutes(-1), Recommendations = [item] };
        new PlaylistExposureHistory(DirectoryPath, files, files.File.WriteAllText) { Clock = clock }
            .ReplayPublished(Owner, new PlaylistExposureHistory.Publication(Guid.NewGuid(), Start, [First], [First.LibraryId], selection));
        clock.Now = Start.AddMinutes(-5);
        var restarted = new PlaylistExposureHistory(DirectoryPath, files, files.File.WriteAllText) { Clock = clock };
        var restored = restarted.LastPublishedSelection(Owner)!;
        Assert.Equal(selection.GeneratedAt, restored.GeneratedAt);
        var prediction = Assert.Single(restored.Recommendations);
        Assert.Equal(.84, prediction.Score);
        Assert.Equal(features.ToVector(), prediction.ScoringFeatures!.ToVector());
        Assert.False(prediction.ScoringFeatures.HasRatingMetadata);
        prediction.Score = .01;
        Assert.Equal(.84, Assert.Single(restarted.LastPublishedSelection(Owner)!.Recommendations).Score);
        var node = JsonNode.Parse(files.File.ReadAllText(OwnerPath))!;
        node["Selection"]!["Recommendations"]![0]!["Score"] = .99;
        files.File.WriteAllText(OwnerPath, node.ToJsonString());
        Assert.Throws<IOException>(() => restarted.LastPublishedSelection(Owner));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PredictionCompactionCannotBypassEitherInputOrPhysicalHistoryBudgets(bool oversizedInputs)
    {
        const int budget = 80 * 1024;
        var files = new MockFileSystem();
        var history = new PlaylistExposureHistory(DirectoryPath, files, files.File.WriteAllText, maximumBytes: budget) { Clock = new Clock(Start) };
        history.RecordPublished(Owner, Guid.NewGuid(), [First]);
        var original = files.File.ReadAllText(OwnerPath);
        var item = new RecommendedItem
        {
            ItemId = First.LibraryId, Name = oversizedInputs ? new string('x', 100 * 1024) : "bounded name",
            TitleMetadata = new() { TmdbId = First.TmdbId, FetchedAtUtc = Start.AddDays(-1), Overview = oversizedInputs ? "small metadata" : Convert.ToBase64String(RandomNumberGenerator.GetBytes(200 * 1024)) }
        };
        var selection = new RecommendationResult { UserId = Owner, GeneratedAt = Start, Recommendations = [item] };
        var principal = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(selection, PlaylistPredictionCodec.HistorySizingOptions));
        var physical = Encoding.UTF8.GetByteCount(JsonSerializer.Serialize(selection, PlaylistPredictionCodec.HistoryOptions));
        Assert.Equal(oversizedInputs, principal > budget);
        Assert.Equal(!oversizedInputs, physical > budget);
        Assert.Throws<IOException>(() => history.ReplayPublished(Owner, new PlaylistExposureHistory.Publication(Guid.NewGuid(), Start, [First], [First.LibraryId], selection)));
        Assert.Equal(original, files.File.ReadAllText(OwnerPath));
        Assert.False(files.File.Exists(OwnerPath + ".pending"));
        Assert.Null(history.LastPublishedSelection(Owner));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void UnreadablePredictionSnapshotsAreRejectedWithoutChangingCommittedHistory(bool defaultDate)
    {
        var files = new MockFileSystem();
        var history = new PlaylistExposureHistory(DirectoryPath, files, files.File.WriteAllText) { Clock = new Clock(Start) };
        history.RecordPublished(Owner, Guid.NewGuid(), [First]);
        var before = files.File.ReadAllText(OwnerPath);
        var selection = new RecommendationResult { UserId = Owner, GeneratedAt = defaultDate ? default : DateTime.UnixEpoch, Recommendations = [new() { ItemId = First.LibraryId, Score = .9 }] };
        var receipt = new PlaylistExposureHistory.Publication(Guid.NewGuid(), Start, [First], [First.LibraryId], selection);
        Assert.Throws<ArgumentException>(() => history.ReplayPublished(Owner, receipt));
        Assert.Equal(before, files.File.ReadAllText(OwnerPath));
        Assert.False(files.File.Exists(OwnerPath + ".pending"));
        selection.GeneratedAt = Start;
        Assert.Throws<ArgumentException>(() => history.ReplayPublished(Owner, receipt));
        history.ReplayPublished(Owner, new PlaylistExposureHistory.Publication(receipt.Playlist, Start, [First], [First.LibraryId], selection));
        Assert.Equal(Start, new PlaylistExposureHistory(DirectoryPath, files, files.File.WriteAllText).LastPublishedSelection(Owner)!.GeneratedAt);
    }

    [Fact]
    public async Task DetachedPredictionPreparationDoesNotHoldTheGlobalHistoryGate()
    {
        using var preparing = new ManualResetEventSlim();
        using var release = new ManualResetEventSlim();
        var history = new PlaylistExposureHistory
        {
            Clock = new Clock(Start),
            BeforePredictionEncoding = () =>
            {
                preparing.Set();
                Assert.True(release.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            }
        };
        var selection = new RecommendationResult { UserId = Owner, GeneratedAt = Start, Recommendations = [new() { ItemId = First.LibraryId, TitleMetadata = new() { TmdbId = First.TmdbId, FetchedAtUtc = Start.AddDays(-1), Overview = new string('x', 64 * 1024) } }] };
        var receipt = new PlaylistExposureHistory.Publication(Guid.NewGuid(), Start, [First], [First.LibraryId], selection);
        var publishing = Task.Run(() => history.ReplayPublished(Owner, receipt), TestContext.Current.CancellationToken);
        try
        {
            Assert.True(preparing.Wait(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            var otherOwner = Guid.NewGuid();
            var reading = Task.Run(() => history.CapturePenalties(otherOwner, [First]), TestContext.Current.CancellationToken);
            var penalties = await reading.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken).ConfigureAwait(true);
            Assert.Equal(0, penalties[First.LibraryId]);
        }
        finally
        {
            release.Set();
            await publishing.ConfigureAwait(true);
        }

        Assert.Equal(Start, history.LastPublishedSelection(Owner)!.GeneratedAt);
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("failure")]
    [InlineData("veto")]
    public void UnconfirmedPruningCannotDeleteAnUncommittedFirstPublication(string outcome)
    {
        var files = new MockFileSystem();
        var clock = new Clock(Start);
        var writeFails = true;
        var markerDeleteFails = outcome == "veto";
        void Delete(string path)
        {
            if (markerDeleteFails && path.EndsWith(".pruning", StringComparison.Ordinal)) throw new IOException("provisional marker cleanup unavailable");
            files.File.Delete(path);
        }

        var history = new PlaylistExposureHistory(DirectoryPath, files, (path, text) =>
        {
            if (path == OwnerPath && writeFails) throw new IOException("first publication cannot commit");
            files.File.WriteAllText(path, text);
        }, delete: Delete) { Clock = clock };
        Assert.Throws<IOException>(() => history.RecordPublished(Owner, Guid.NewGuid(), [First]));
        var pending = files.File.ReadAllText(OwnerPath + ".pending");
        var checks = 0;
        bool Inactive(Guid _)
        {
            if (++checks == 1) return true;
            return outcome switch { "cancel" => throw new OperationCanceledException(), "failure" => throw new IOException("owner lookup failed"), _ => false };
        }

        if (outcome == "cancel") Assert.Throws<OperationCanceledException>(() => history.PruneInactive(new HashSet<Guid>(), Inactive));
        else Assert.Throws<IOException>(() => history.PruneInactive(new HashSet<Guid>(), Inactive));
        Assert.Equal(pending, files.File.ReadAllText(OwnerPath + ".pending"));
        writeFails = false;
        clock.Now = Start.AddDays(7);
        var restarted = new PlaylistExposureHistory(DirectoryPath, files, files.File.WriteAllText, delete: Delete) { Clock = clock };
        Assert.Equal(.175, restarted.CapturePenalties(Owner, [First])[First.LibraryId], 12);
        Assert.Equal(.175, history.CapturePenalties(Owner, [First])[First.LibraryId], 12);
        Assert.True(files.File.Exists(OwnerPath));
        Assert.False(files.File.Exists(OwnerPath + ".pending"));
    }

    [Fact]
    public void LegacyPruneMarkersAreNotProofOfConfirmedDeletionIntent()
    {
        var files = new MockFileSystem();
        var history = new PlaylistExposureHistory(DirectoryPath, files, (path, text) =>
        {
            if (path == OwnerPath) throw new IOException("first publication cannot commit");
            files.File.WriteAllText(path, text);
        }) { Clock = new Clock(Start) };
        Assert.Throws<IOException>(() => history.RecordPublished(Owner, Guid.NewGuid(), [First]));
        files.File.WriteAllText(OwnerPath + ".pruning", Owner.ToString("N"));
        var restored = new PlaylistExposureHistory(DirectoryPath, files, files.File.WriteAllText) { Clock = new Clock(Start) };
        Assert.Equal(.30, restored.CapturePenalties(Owner, [First])[First.LibraryId]);
        Assert.False(files.File.Exists(OwnerPath + ".pruning"));
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public void ReenabledOwnersKeepHistoryWhenConfirmationWritesOrVetoCleanupFail(bool pendingOnly, bool cleanupFails, bool confirmationThrows)
    {
        var files = new MockFileSystem();
        var active = false;
        var failMain = pendingOnly;
        var clock = new Clock(Start);
        var history = ConfirmationPruneHistory(files, clock, () => failMain, () => active = true, cleanupFails, confirmationThrows);
        if (pendingOnly) Assert.Throws<IOException>(() => history.RecordPublished(Owner, Guid.NewGuid(), [First]));
        else history.RecordPublished(Owner, Guid.NewGuid(), [First]);
        var source = pendingOnly ? OwnerPath + ".pending" : OwnerPath;
        var before = files.File.ReadAllText(source);
        if (confirmationThrows || cleanupFails) Assert.Throws<IOException>(() => history.PruneInactive(new HashSet<Guid>(), _ => !active));
        else Assert.Equal(0, history.PruneInactive(new HashSet<Guid>(), _ => !active));
        Assert.Equal(before, files.File.ReadAllText(source));
        failMain = false;
        clock.Now = Start.AddDays(7);
        Assert.Equal(.175, new PlaylistExposureHistory(DirectoryPath, files, files.File.WriteAllText, delete: path => DeleteVetoMarker(files, cleanupFails, path)) { Clock = clock }.CapturePenalties(Owner, [First])[First.LibraryId], 12);
        Assert.Equal(.175, history.CapturePenalties(Owner, [First])[First.LibraryId], 12);
    }

    [Theory]
    [InlineData(false, "before-retire")]
    [InlineData(true, "before-retire")]
    [InlineData(false, "after-retire")]
    [InlineData(true, "after-retire")]
    [InlineData(false, "pending-delete")]
    [InlineData(true, "pending-delete")]
    [InlineData(false, "required-delete")]
    [InlineData(true, "required-delete")]
    [InlineData(false, "retired-before")]
    [InlineData(true, "retired-before")]
    [InlineData(false, "retired-after")]
    [InlineData(true, "retired-after")]
    [InlineData(false, "marker-before")]
    [InlineData(true, "marker-before")]
    [InlineData(false, "marker-after")]
    [InlineData(true, "marker-after")]
    public void PruneRecoveryDistinguishesFailedPreparationFromEveryStartedCleanupFault(bool pendingOnly, string fault)
    {
        ArgumentNullException.ThrowIfNull(fault);
        var files = new MockFileSystem();
        var interruptions = new PruneInterruption(files, pendingOnly, fault);
        var history = new PlaylistExposureHistory(DirectoryPath, files, interruptions.Write, delete: interruptions.Delete, move: interruptions.Move) { Clock = new Clock(Start) };
        if (pendingOnly) Assert.Throws<IOException>(() => history.RecordPublished(Owner, Guid.NewGuid(), [First]));
        else history.RecordPublished(Owner, Guid.NewGuid(), [First]);
        interruptions.Armed = true;
        Assert.Throws<IOException>(() => history.PruneInactive(new HashSet<Guid>(), _ => true));
        var expected = fault == "before-retire" ? .30 : 0;
        Assert.Equal(expected, history.CapturePenalties(Owner, [First])[First.LibraryId]);
        Assert.Equal(expected, new PlaylistExposureHistory(DirectoryPath, files, files.File.WriteAllText) { Clock = new Clock(Start) }.CapturePenalties(Owner, [First])[First.LibraryId]);
        Assert.False(files.File.Exists(OwnerPath + ".retired"));
        Assert.False(files.File.Exists(OwnerPath + ".pruning"));
    }

    [Fact]
    public void RestoredValidHistoryKeepsTheRetiredRequiredSentinel()
    {
        var files = new MockFileSystem();
        var initial = new PlaylistExposureHistory(DirectoryPath, files, files.File.WriteAllText) { Clock = new Clock(Start) };
        initial.RecordPublished(Owner, Guid.NewGuid(), [First]);
        var committed = files.File.ReadAllText(OwnerPath);
        files.File.Delete(OwnerPath);
        var history = new PlaylistExposureHistory(DirectoryPath, files, files.File.WriteAllText, move: (source, target) =>
        {
            files.File.Move(source, target);
            files.File.WriteAllText(OwnerPath, committed);
            throw new IOException("valid history restored after sentinel retirement");
        }) { Clock = new Clock(Start) };
        Assert.Throws<IOException>(() => history.PruneInactive(new HashSet<Guid>(), _ => true));
        var restored = new PlaylistExposureHistory(DirectoryPath, files, files.File.WriteAllText) { Clock = new Clock(Start) };
        Assert.Equal(.30, restored.CapturePenalties(Owner, [First])[First.LibraryId]);
        Assert.True(files.File.Exists(OwnerPath + ".required"));
        files.File.Delete(OwnerPath);
        Assert.Throws<IOException>(() => new PlaylistExposureHistory(DirectoryPath, files, files.File.WriteAllText).CapturePenalties(Owner, [First]));
    }

    [Theory]
    [InlineData("none")]
    [InlineData("before")]
    [InlineData("after")]
    public void CommittedSourceRecoveryRestoresRequiredSentinelBeforeDiscardingRetirementEvidence(string writeFailure)
    {
        ArgumentNullException.ThrowIfNull(writeFailure);
        var files = new MockFileSystem();
        var clock = new Clock(Start);
        var first = new PlaylistExposureHistory(DirectoryPath, files, files.File.WriteAllText) { Clock = clock };
        first.RecordPublished(Owner, Guid.NewGuid(), [First]);
        var committed = files.File.ReadAllText(OwnerPath);
        var pruning = new PlaylistExposureHistory(DirectoryPath, files, files.File.WriteAllText, delete: path =>
        {
            if (path == OwnerPath + ".retired")
            {
                files.File.WriteAllText(OwnerPath, committed);
                throw new IOException("committed history restored before retirement cleanup");
            }

            files.File.Delete(path);
        }) { Clock = clock };
        Assert.Throws<IOException>(() => pruning.PruneInactive(new HashSet<Guid>(), _ => true));
        Assert.False(files.File.Exists(OwnerPath + ".required"));
        Assert.True(files.File.Exists(OwnerPath + ".retired"));
        var fails = writeFailure != "none";
        var recovered = new PlaylistExposureHistory(DirectoryPath, files, (path, text) =>
        {
            if (fails && path == OwnerPath + ".required")
            {
                if (writeFailure == "after") files.File.WriteAllText(path, text);
                throw new IOException("required sentinel write unavailable");
            }

            files.File.WriteAllText(path, text);
        }) { Clock = clock };
        clock.Now = Start.AddDays(7);
        if (fails)
        {
            Assert.Throws<IOException>(() => recovered.CapturePenalties(Owner, [First]));
            Assert.True(files.File.Exists(OwnerPath + ".retired"));
            Assert.True(files.File.Exists(OwnerPath + ".pruning"));
            Assert.Equal(committed, files.File.ReadAllText(OwnerPath));
            fails = false;
        }

        Assert.Equal(.175, recovered.CapturePenalties(Owner, [First])[First.LibraryId], 12);
        Assert.Equal(Owner.ToString("N"), files.File.ReadAllText(OwnerPath + ".required"));
        Assert.False(files.File.Exists(OwnerPath + ".retired"));
        Assert.False(files.File.Exists(OwnerPath + ".pruning"));
        files.File.Delete(OwnerPath);
        Assert.Throws<IOException>(() => new PlaylistExposureHistory(DirectoryPath, files, files.File.WriteAllText) { Clock = clock }.CapturePenalties(Owner, [First]));
    }

    [Theory]
    [InlineData("cancel")]
    [InlineData("failure")]
    [InlineData("veto")]
    public void LastInactivityLookupFailureNeverMakesAConfirmedPreparationActionable(string outcome)
    {
        ArgumentNullException.ThrowIfNull(outcome);
        var files = new MockFileSystem();
        var history = new PlaylistExposureHistory(DirectoryPath, files, (path, text) =>
        {
            if (path == OwnerPath) throw new IOException("first publication cannot commit");
            files.File.WriteAllText(path, text);
        }, delete: path =>
        {
            if (path.EndsWith(".pruning", StringComparison.Ordinal)) throw new IOException("veto cleanup unavailable");
            files.File.Delete(path);
        }) { Clock = new Clock(Start) };
        Assert.Throws<IOException>(() => history.RecordPublished(Owner, Guid.NewGuid(), [First]));
        var pending = files.File.ReadAllText(OwnerPath + ".pending");
        var checks = 0;
        bool Inactive(Guid _) => ++checks < 3 || outcome switch { "cancel" => throw new OperationCanceledException(), "failure" => throw new IOException("last lookup failed"), _ => false };
        if (outcome == "cancel") Assert.Throws<OperationCanceledException>(() => history.PruneInactive(new HashSet<Guid>(), Inactive));
        else Assert.Throws<IOException>(() => history.PruneInactive(new HashSet<Guid>(), Inactive));
        Assert.Equal(pending, files.File.ReadAllText(OwnerPath + ".pending"));
        Assert.False(files.File.Exists(OwnerPath + ".retired"));
        Assert.Equal(.30, new PlaylistExposureHistory(DirectoryPath, files, files.File.WriteAllText) { Clock = new Clock(Start) }.CapturePenalties(Owner, [First])[First.LibraryId]);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("owner")]
    [InlineData("source")]
    [InlineData("legacy")]
    public void RetiredEvidenceWithoutValidOwnerAndSourceProvenanceNeverAuthorizesDeletion(string invalid)
    {
        var files = new MockFileSystem();
        new PlaylistExposureHistory(DirectoryPath, files, files.File.WriteAllText) { Clock = new Clock(Start) }.RecordPublished(Owner, Guid.NewGuid(), [First]);
        var committed = files.File.ReadAllText(OwnerPath);
        files.File.WriteAllText(OwnerPath + ".retired", committed);
        if (invalid != "missing")
        {
            var marker = new JsonObject { ["Owner"] = invalid == "owner" ? Guid.NewGuid() : Owner, ["Confirmed"] = true };
            if (invalid != "legacy") marker["Source"] = invalid == "source" ? 99 : 0;
            files.File.WriteAllText(OwnerPath + ".pruning", marker.ToJsonString());
        }

        var history = new PlaylistExposureHistory(DirectoryPath, files, files.File.WriteAllText) { Clock = new Clock(Start) };
        Assert.Throws<IOException>(() => history.CapturePenalties(Owner, [First]));
        Assert.Equal(committed, files.File.ReadAllText(OwnerPath));
        Assert.Equal(committed, files.File.ReadAllText(OwnerPath + ".retired"));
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void InterruptedInactivePruningRecoversForAReenabledOwnerWithoutMaskingUnexpectedFileLoss(bool failMain)
    {
        var files = new MockFileSystem();
        var failed = true;
        var history = new PlaylistExposureHistory(DirectoryPath, files, files.File.WriteAllText, delete: path =>
        {
            if (failed && !failMain && path == OwnerPath + ".required")
            {
                failed = false;
                throw new IOException("inactive cleanup interrupted");
            }

            files.File.Delete(path);
        }, move: (source, target) =>
        {
            if (failed && failMain && source == OwnerPath)
            {
                failed = false;
                throw new IOException("retirement interrupted before the first mutation");
            }

            files.File.Move(source, target);
        }) { Clock = new Clock(Start) };
        history.RecordPublished(Owner, Guid.NewGuid(), [First]);
        Assert.Throws<IOException>(() => history.PruneInactive(new HashSet<Guid>(), _ => true));
        Assert.True(files.File.Exists(OwnerPath + ".pruning"));
        var penalty = history.CapturePenalties(Owner, [First])[First.LibraryId];
        Assert.Equal(failMain ? .30 : 0, penalty);
        Assert.False(files.File.Exists(OwnerPath + ".pruning"));
        var restarted = new PlaylistExposureHistory(DirectoryPath, files, files.File.WriteAllText) { Clock = new Clock(Start) };
        Assert.Equal(failMain ? .30 : 0, restarted.CapturePenalties(Owner, [First])[First.LibraryId]);
        if (failMain)
        {
            files.File.Delete(OwnerPath);
            Assert.Throws<IOException>(() => restarted.CapturePenalties(Owner, [First]));
        }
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

    private static PlaylistExposureHistory ConfirmationPruneHistory(MockFileSystem files, TimeProvider clock, Func<bool> failMain, Action reenable, bool cleanupFails, bool confirmationThrows)
        => new(DirectoryPath, files, (path, text) =>
        {
            if (failMain() && path == OwnerPath) throw new IOException("first publication cannot commit");
            files.File.WriteAllText(path, text);
            if (path.EndsWith(".pruning", StringComparison.Ordinal) && JsonNode.Parse(text)!["Confirmed"]!.GetValue<bool>())
            {
                reenable();
                if (confirmationThrows) throw new IOException("confirmation persisted before the failure");
            }
        }, delete: path => DeleteVetoMarker(files, cleanupFails, path)) { Clock = clock };

    private static void DeleteVetoMarker(MockFileSystem files, bool cleanupFails, string path)
    {
        if (cleanupFails && path.EndsWith(".pruning", StringComparison.Ordinal)) throw new IOException("veto cleanup unavailable");
        files.File.Delete(path);
    }

    private sealed class PruneInterruption(MockFileSystem files, bool pendingOnly, string fault)
    {
        private bool _failOnce = true;
        internal bool Armed { get; set; }

        internal void Write(string path, string text)
        {
            if (!Armed && pendingOnly && path == OwnerPath) throw new IOException("first publication pending");
            files.File.WriteAllText(path, text);
        }

        internal void Delete(string path)
        {
            var target = fault switch
            {
                "pending-delete" => OwnerPath + ".pending",
                "required-delete" => OwnerPath + ".required",
                "retired-before" or "retired-after" => OwnerPath + ".retired",
                "marker-before" or "marker-after" => OwnerPath + ".pruning",
                _ => string.Empty
            };
            if (Armed && _failOnce && path == target)
            {
                _failOnce = false;
                if (fault.EndsWith("after", StringComparison.Ordinal)) files.File.Delete(path);
                throw new IOException("cleanup interrupted");
            }

            files.File.Delete(path);
        }

        internal void Move(string source, string target)
        {
            if (Armed && _failOnce && fault == "before-retire") { _failOnce = false; throw new IOException("retirement not started"); }
            files.File.Move(source, target);
            if (Armed && _failOnce && fault == "after-retire") { _failOnce = false; throw new IOException("retirement started"); }
        }
    }

    private sealed class Clock(DateTime now) : TimeProvider
    {
        internal DateTime Now { get; set; } = now;
        public override DateTimeOffset GetUtcNow() => new(Now);
    }
}
