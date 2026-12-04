using System.Collections.Immutable;
using System.Diagnostics;
using System.IO.Abstractions.TestingHelpers;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.JellyfinHelper.Services;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Playlist;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Recommendation.Playlist;

/// <summary>Portable checksums and exact admitted writes, without weakening original receipt or prediction integrity.</summary>
public sealed class PlaylistPublicationChecksumTests
{
    private static readonly Guid Owner = Guid.Parse("11111111-2222-3333-4444-555555555555");
    private static readonly Guid Playlist = Guid.Parse("55555555-4444-3333-2222-111111111111");
    private static readonly PlaylistExposureHistory.Title Title = new(Guid.Parse("00000001-0000-0000-0000-000000000000"), 37854, true);
    private static readonly DateTime At = new(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
    private const string ChildDirectoryVariable = "JFH_PLAYLIST_CHECKSUM_CHILD_DIRECTORY";
    private const string ChildParentVariable = "JFH_PLAYLIST_CHECKSUM_PARENT_PROCESS";
    private static string MemoryDirectory => Path.GetFullPath(Path.Join(Path.GetTempPath(), "opencode", "playlist-checksum-memory"));
    private static string MemoryPath => Path.Join(MemoryDirectory, Owner.ToString("N") + ".json");

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, false, true)]
    [InlineData(true, true, true)]
    public void LegacyReceiptsPreserveTheirOriginalDictionaryOrderNewlinesAndPendingBytes(bool packed, bool windows, bool pending)
    {
        var files = new MockFileSystem();
        files.Directory.CreateDirectory(MemoryDirectory);
        var original = LegacyEnvelope(packed, windows);
        var source = MemoryPath + (pending ? ".pending" : string.Empty);
        files.File.WriteAllText(source, original);
        files.File.WriteAllText(MemoryPath + ".required", Owner.ToString("N"));
        var history = new PlaylistExposureHistory(MemoryDirectory, files, files.File.WriteAllText) { Clock = new Clock() };
        AssertSelection(history.LastPublishedSelection(Owner)!);
        Assert.Equal(.30, history.CapturePenalties(Owner, [Title])[Title.LibraryId]);
        Assert.Equal(original, files.File.ReadAllText(MemoryPath));
        Assert.Equal(2, JsonNode.Parse(files.File.ReadAllText(MemoryPath))!["Version"]!.GetValue<int>());
        Assert.False(files.File.Exists(MemoryPath + ".pending"));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LegacyNullPredictionsRemainReadableWithoutInventingInputs(bool missingSelection)
    {
        var entries = Entries();
        var envelope = JsonSerializer.SerializeToNode(new { Version = 2, Owner, Checksum = Digest(JsonSerializer.Serialize(entries.OrderBy(pair => pair.Key)) + "null"), Entries = entries, Selection = (object?)null })!;
        if (missingSelection) envelope.AsObject().Remove("Selection");
        var original = envelope.ToJsonString();
        var files = new MockFileSystem();
        files.AddFile(MemoryPath, new MockFileData(original));
        var history = new PlaylistExposureHistory(MemoryDirectory, files, files.File.WriteAllText) { Clock = new Clock() };
        Assert.Null(history.LastPublishedSelection(Owner));
        Assert.Equal(.30, history.CapturePenalties(Owner, [Title])[Title.LibraryId]);
        Assert.Equal(original, files.File.ReadAllText(MemoryPath));
    }

    [Fact]
    public void V3DigestPinsScientificNotationAndNonAsciiTextAcrossSerializerUpgrades()
    {
        var selection = new RecommendationResult
        {
            UserId = Owner, GeneratedAt = At,
            Recommendations = [new() { ItemId = Title.LibraryId, Name = "Été – 海賊", Score = .00001 }]
        };
        Assert.Equal("1E0FF4636EF70E02A4EDA3E45FEB421B409145C0FE921F35E97525E48270CC98",
            PlaylistPublicationChecksum.Compute("[]", selection));
    }

    [Fact]
    public void NewReceiptsHaveTheSameChecksumForEquivalentMetadataWithDifferentHashIterationOrders()
    {
        var first = Publish(Selection(new FieldOrderComparer(false)));
        var second = Publish(Selection(new FieldOrderComparer(true)));
        Assert.Equal(3, first["Version"]!.GetValue<int>());
        Assert.Equal(first["Checksum"]!.GetValue<string>(), second["Checksum"]!.GetValue<string>());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BothHistoryWritesUseTheExactSameAdmittedStringEvenAfterAnInterruptedAttempt(bool retry)
    {
        var files = new MockFileSystem();
        var writes = new List<string>();
        var failed = false;
        var history = new PlaylistExposureHistory(MemoryDirectory, files, (path, text) =>
        {
            if (path == MemoryPath || path == MemoryPath + ".pending")
            {
                writes.Add(text);
                if (retry && !failed && path == MemoryPath)
                {
                    failed = true;
                    throw new IOException("committed write interrupted");
                }
            }

            files.File.WriteAllText(path, text);
        }) { Clock = new Clock() };
        var receipt = Receipt(Selection());
        if (retry)
        {
            Assert.Throws<IOException>(() => history.ReplayPublished(Owner, receipt));
            AssertSelection(history.LastPublishedSelection(Owner)!);
        }
        else
        {
            history.ReplayPublished(Owner, receipt);
        }
        Assert.True(writes.Count >= 2);
        Assert.All(writes.Skip(1), text => Assert.Same(writes[0], text));
        AssertSelection(new PlaylistExposureHistory(MemoryDirectory, files, files.File.WriteAllText) { Clock = new Clock() }.LastPublishedSelection(Owner)!);
    }

    [Theory]
    [InlineData(false, "score")]
    [InlineData(true, "score")]
    [InlineData(false, "field-time")]
    [InlineData(true, "field-time")]
    [InlineData(false, "extra-field")]
    [InlineData(true, "extra-field")]
    [InlineData(false, "publication-time")]
    [InlineData(true, "publication-time")]
    [InlineData(false, "owner")]
    [InlineData(true, "owner")]
    [Trait("Category", "Security")]
    public void PreservingOnlyThePackedChecksumCannotAuthorizeChangedLegacyEvidence(bool packed, string damage)
    {
        var envelope = JsonNode.Parse(LegacyEnvelope(packed, windows: false))!;
        var selection = packed ? Decode(envelope["Selection"]!) : envelope["Selection"]!;
        TamperLegacyPrediction(selection, packed, damage);
        if (damage == "publication-time") envelope["Entries"]![Title.LibraryId.ToString()]!["PublishedAtUtc"] = At.AddDays(-5);
        if (damage == "owner") envelope["Owner"] = Guid.NewGuid();
        if (packed) envelope["Selection"] = Pack(selection);
        var damaged = envelope.ToJsonString();
        var files = new MockFileSystem();
        files.AddFile(MemoryPath, new MockFileData(damaged));
        Assert.Throws<IOException>(() => new PlaylistExposureHistory(MemoryDirectory, files, files.File.WriteAllText) { Clock = new Clock() }.LastPublishedSelection(Owner));
        Assert.Equal(damaged, files.File.ReadAllText(MemoryPath));
    }

    [Theory]
    [InlineData("score")]
    [InlineData("field-time")]
    [InlineData("array-order")]
    [InlineData("checksum")]
    [InlineData("downgrade")]
    [Trait("Category", "Security")]
    public void CanonicalReceiptsStillRejectChangedValuesArrayOrderAndChecksumDowngrades(string damage)
    {
        var envelope = Publish(Selection());
        var files = new MockFileSystem();
        files.AddFile(MemoryPath, new MockFileData(envelope.ToJsonString()));
        AssertSelection(new PlaylistExposureHistory(MemoryDirectory, files, files.File.WriteAllText) { Clock = new Clock() }.LastPublishedSelection(Owner)!);
        var selection = Decode(envelope["Selection"]!);
        if (damage == "score") selection["recommendations"]![0]!["score"] = .99;
        if (damage == "field-time") selection["recommendations"]![0]!["titleMetadata"]!["fieldFetchedAtUtc"]!["Year"] = At;
        if (damage == "array-order") selection["recommendations"]![0]!["titleMetadata"]!["sourceGenres"] = new JsonArray("Adventure", "Anime");
        if (damage == "checksum") envelope["Checksum"] = new string('0', 64);
        if (damage == "downgrade") envelope["Version"] = 2;
        envelope["Selection"] = Pack(selection);
        var damaged = envelope.ToJsonString();
        files.File.WriteAllText(MemoryPath, damaged);
        Assert.Throws<IOException>(() => new PlaylistExposureHistory(MemoryDirectory, files, files.File.WriteAllText) { Clock = new Clock() }.LastPublishedSelection(Owner));
        Assert.Equal(damaged, files.File.ReadAllText(MemoryPath));
    }

    [Theory]
    [InlineData("null")]
    [InlineData("version-zero")]
    [InlineData("version-future")]
    [InlineData("entries-null")]
    [InlineData("entries-over-limit")]
    [Trait("Category", "Security")]
    public void InvalidHistoryRootsVersionsAndEntryCataloguesCannotBecomeAnEmptyBaseline(string damage)
    {
        var entries = Entries();
        if (damage == "entries-over-limit") entries.Add(Guid.Parse("00000002-0000-0000-0000-000000000000"), new { Item = Title with { LibraryId = Guid.Parse("00000002-0000-0000-0000-000000000000") }, PublishedAtUtc = At, Playlist });
        var envelope = JsonNode.Parse(LegacyEnvelope(false, false, entriesOverride: entries))!;
        if (damage == "version-zero") envelope["Version"] = 0;
        if (damage == "version-future") envelope["Version"] = 4;
        if (damage == "entries-null") envelope["Entries"] = null;
        var text = damage == "null" ? "null" : envelope.ToJsonString();
        var files = new MockFileSystem();
        files.AddFile(MemoryPath, new MockFileData(text));
        var history = new PlaylistExposureHistory(MemoryDirectory, files, files.File.WriteAllText, maximumEntries: 1) { Clock = new Clock() };
        Assert.Throws<IOException>(() => history.CapturePenalties(Owner, [Title]));
        Assert.Equal(text, files.File.ReadAllText(MemoryPath));
        Assert.False(files.File.Exists(MemoryPath + ".pending"));
    }

    [Theory]
    [InlineData("library")]
    [InlineData("provider")]
    [InlineData("playlist")]
    [InlineData("date")]
    [InlineData("key")]
    [Trait("Category", "Security")]
    public void AnIntactChecksumCannotAuthorizeInvalidPhysicalPublicationProvenance(string damage)
    {
        var item = Title;
        var playlist = Playlist;
        var date = At;
        var key = Title.LibraryId;
        if (damage == "library") item = item with { LibraryId = Guid.Empty };
        if (damage == "provider") item = item with { TmdbId = -1 };
        if (damage == "playlist") playlist = Guid.Empty;
        if (damage == "date") date = DateTime.UnixEpoch;
        if (damage == "key") key = Guid.NewGuid();
        var entries = new Dictionary<Guid, object> { [key] = new { Item = item, PublishedAtUtc = date, Playlist = playlist } };
        var text = LegacyEnvelope(false, false, entriesOverride: entries);
        var files = new MockFileSystem();
        files.AddFile(MemoryPath, new MockFileData(text));
        Assert.Throws<IOException>(() => new PlaylistExposureHistory(MemoryDirectory, files, files.File.WriteAllText) { Clock = new Clock() }.LastPublishedSelection(Owner));
        Assert.Equal(text, files.File.ReadAllText(MemoryPath));
    }

    [Theory]
    [InlineData("date")]
    [InlineData("owner")]
    [InlineData("count")]
    [InlineData("null-item")]
    [InlineData("null-contrast")]
    [Trait("Category", "Security")]
    public void AnIntactChecksumCannotAuthorizeUnreadableOrDifferentlyOwnedPredictions(string damage)
    {
        var selection = Selection();
        if (damage == "date") selection.GeneratedAt = DateTime.UnixEpoch;
        if (damage == "owner") selection.UserId = Guid.NewGuid();
        if (damage == "count") for (var index = 0; index < 100; index++) selection.Recommendations.Add(new RecommendedItem { ItemId = Guid.NewGuid(), Name = "bounded unowned prediction" });
        if (damage == "null-item") selection.Recommendations.Add(null!);
        if (damage == "null-contrast") selection = new RecommendationResult { UserId = Owner, GeneratedAt = selection.GeneratedAt, Recommendations = selection.Recommendations, TrainingContrasts = [null!] };
        var text = LegacyEnvelope(false, false, selection);
        var files = new MockFileSystem();
        files.AddFile(MemoryPath, new MockFileData(text));
        Assert.Throws<IOException>(() => new PlaylistExposureHistory(MemoryDirectory, files, files.File.WriteAllText) { Clock = new Clock() }.LastPublishedSelection(Owner));
        Assert.Equal(text, files.File.ReadAllText(MemoryPath));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Security")]
    public void ASeparateValidCommittedHistoryCannotOverwriteCachedOrPendingOwnership(bool pending)
    {
        var files = new MockFileSystem();
        var blockMain = false;
        var history = new PlaylistExposureHistory(MemoryDirectory, files, (path, text) =>
        {
            if (blockMain && path == MemoryPath) throw new IOException("pending commit blocked");
            files.File.WriteAllText(path, text);
        }) { Clock = new Clock() };
        history.ReplayPublished(Owner, Receipt(Selection()));
        string? pendingText = null;
        if (pending)
        {
            blockMain = true;
            var next = Selection();
            next.Recommendations[0].Score = .8;
            Assert.Throws<IOException>(() => history.ReplayPublished(Owner, Receipt(next)));
            pendingText = files.File.ReadAllText(MemoryPath + ".pending");
        }

        var foreign = Selection();
        foreign.Recommendations[0].Score = .9;
        var restoredOtherHistory = Publish(foreign).ToJsonString();
        files.File.WriteAllText(MemoryPath, restoredOtherHistory);
        Assert.Throws<IOException>(() => history.LastPublishedSelection(Owner));
        Assert.Equal(restoredOtherHistory, files.File.ReadAllText(MemoryPath));
        if (pending) Assert.Equal(pendingText, files.File.ReadAllText(MemoryPath + ".pending"));
    }

    [Fact]
    public void ASecondPublicationCommittedBeforeAnIoFailureRecoversItsExactPendingReceiptWithoutAnotherMainWrite()
    {
        var files = new MockFileSystem();
        var reportFailure = false;
        var writes = 0;
        var history = new PlaylistExposureHistory(MemoryDirectory, files, (path, text) =>
        {
            files.File.WriteAllText(path, text);
            if (path == MemoryPath)
            {
                writes++;
                if (reportFailure) { reportFailure = false; throw new IOException("main commit succeeded before reporting failure"); }
            }
        }) { Clock = new Clock() };
        history.ReplayPublished(Owner, Receipt(Selection()));
        var next = Selection();
        next.Recommendations[0].Score = .8;
        reportFailure = true;
        Assert.Throws<IOException>(() => history.ReplayPublished(Owner, Receipt(next)));
        var committed = files.File.ReadAllText(MemoryPath);
        Assert.Equal(.8, Assert.Single(history.LastPublishedSelection(Owner)!.Recommendations).Score);
        Assert.Equal(2, writes);
        Assert.Equal(committed, files.File.ReadAllText(MemoryPath));
        Assert.False(files.File.Exists(MemoryPath + ".pending"));
    }

    [Fact]
    public void LegacyProfileDictionariesAndWatchedRowsRetainTheirOpaqueKeysAndRecordedValues()
    {
        var selection = Selection();
        selection.Profile = new UserWatchProfile
        {
            UserId = Owner, UserName = "Original owner", FavoriteSeriesIds = [Title.LibraryId],
            GenreDistribution = new() { ["Animation"] = 7, ["Action"] = 3 },
            LanguageProfile = new() { ["JA"] = new LanguageProfileEntry { ChosenCount = 2 } },
            WatchedItems = [new() { ItemId = Title.LibraryId, Name = "Original watched row", Played = true, LastPlayedDate = At.AddDays(-1), Genres = ["Animation"] }]
        };
        var text = LegacyEnvelope(false, true, selection);
        var files = new MockFileSystem();
        files.AddFile(MemoryPath, new MockFileData(text));
        var restored = new PlaylistExposureHistory(MemoryDirectory, files, files.File.WriteAllText) { Clock = new Clock() }.LastPublishedSelection(Owner)!;
        Assert.Equal(Owner, restored.Profile!.UserId);
        Assert.Contains("JA", restored.Profile.LanguageProfile.Keys);
        Assert.Equal(2, restored.Profile.LanguageProfile["JA"].ChosenCount);
        Assert.Equal(7, restored.Profile.GenreDistribution["Animation"]);
        Assert.Equal(At.AddDays(-1), Assert.Single(restored.Profile.WatchedItems).LastPlayedDate);
        Assert.Contains(Title.LibraryId, restored.Profile.FavoriteSeriesIds);
        Assert.Equal(text, files.File.ReadAllText(MemoryPath));
    }

    [Fact]
    public async Task CanonicalReceiptAndItsPredictionsSurviveAnActualWriterReaderProcessBoundary()
    {
        var childDirectory = Environment.GetEnvironmentVariable(ChildDirectoryVariable);
        if (childDirectory is not null)
        {
            Assert.StartsWith(Path.Join(Path.GetTempPath(), "opencode", "playlist-checksum-process-"), childDirectory, StringComparison.Ordinal);
            Assert.NotEqual(Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture), Environment.GetEnvironmentVariable(ChildParentVariable));
            var history = new PlaylistExposureHistory(childDirectory) { Clock = new Clock() };
            var restored = history.LastPublishedSelection(Owner)!;
            AssertSelection(restored);
            history.ReplayPublished(Owner, Receipt(restored));
            Assert.Equal(.30, history.CapturePenalties(Owner, [Title])[Title.LibraryId]);
            return;
        }

        var directory = Path.Join(Path.GetTempPath(), "opencode", "playlist-checksum-process-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var path = Path.Join(directory, Owner.ToString("N") + ".json");
            new PlaylistExposureHistory(directory) { Clock = new Clock() }.ReplayPublished(Owner, Receipt(Selection()));
            var checksum = JsonNode.Parse(await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken).ConfigureAwait(true))!["Checksum"]!.GetValue<string>();
            var start = new ProcessStartInfo("dotnet") { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
            start.ArgumentList.Add(typeof(PlaylistPublicationChecksumTests).Assembly.Location);
            start.ArgumentList.Add("-method");
            start.ArgumentList.Add(typeof(PlaylistPublicationChecksumTests).FullName + "." + nameof(CanonicalReceiptAndItsPredictionsSurviveAnActualWriterReaderProcessBoundary));
            start.ArgumentList.Add("-noLogo");
            start.ArgumentList.Add("-noColor");
            start.ArgumentList.Add("-noAutoReporters");
            start.Environment[ChildDirectoryVariable] = directory;
            start.Environment[ChildParentVariable] = Environment.ProcessId.ToString(System.Globalization.CultureInfo.InvariantCulture);
            using var process = Process.Start(start)!;
            var stdout = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
            var stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
            try
            {
                await process.WaitForExitAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(60), TestContext.Current.CancellationToken).ConfigureAwait(true);
            }
            finally
            {
                if (!process.HasExited) process.Kill(entireProcessTree: true);
            }

            Assert.True(process.ExitCode == 0, (await stdout.ConfigureAwait(true)) + (await stderr.ConfigureAwait(true)));
            Assert.Equal(checksum, JsonNode.Parse(await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken).ConfigureAwait(true))!["Checksum"]!.GetValue<string>());
            AssertSelection(new PlaylistExposureHistory(directory) { Clock = new Clock() }.LastPublishedSelection(Owner)!);
        }
        finally
        {
            Directory.Delete(directory, recursive: true);
        }
    }

    private static JsonNode Publish(RecommendationResult selection)
    {
        var files = new MockFileSystem();
        new PlaylistExposureHistory(MemoryDirectory, files, files.File.WriteAllText) { Clock = new Clock() }.ReplayPublished(Owner, Receipt(selection));
        return JsonNode.Parse(files.File.ReadAllText(MemoryPath))!;
    }

    private static void TamperLegacyPrediction(JsonNode selection, bool packed, string damage)
    {
        var item = selection[packed ? "recommendations" : "Recommendations"]![0]!;
        switch (damage)
        {
            case "score": item[packed ? "score" : "Score"] = .99; break;
            case "field-time":
                var metadata = item[packed ? "titleMetadata" : "TitleMetadata"]!;
                metadata[packed ? "fieldFetchedAtUtc" : "FieldFetchedAtUtc"]!["Year"] = At;
                break;
            case "extra-field": selection["unrecordedPredictionInput"] = 42; break;
        }
    }

    private static PlaylistExposureHistory.Publication Receipt(RecommendationResult selection)
        => new(Playlist, At, [Title], [Title.LibraryId], selection);

    private static Dictionary<Guid, object> Entries()
        => new() { [Title.LibraryId] = new { Item = Title, PublishedAtUtc = At, Playlist } };

    private static string LegacyEnvelope(bool packed, bool windows, RecommendationResult? selectionOverride = null, Dictionary<Guid, object>? entriesOverride = null)
    {
        var selection = selectionOverride ?? Selection();
        var original = JsonSerializer.SerializeToNode(selection, JsonDefaults.Options)!;
        ReverseTimes(original["recommendations"]![0]!["titleMetadata"]!["fieldFetchedAtUtc"]!.AsObject());
        var options = new JsonSerializerOptions(JsonDefaults.Options) { NewLine = windows ? "\r\n" : "\n" };
        var entries = entriesOverride ?? Entries();
        var checksum = Digest(JsonSerializer.Serialize(entries.OrderBy(pair => pair.Key)) + original.ToJsonString(options));
        var stored = packed ? Pack(original) : JsonSerializer.SerializeToNode(selection)!;
        if (!packed) ReverseTimes(stored["Recommendations"]![0]!["TitleMetadata"]!["FieldFetchedAtUtc"]!.AsObject());
        return new JsonObject
        {
            ["Version"] = 2, ["Owner"] = Owner, ["Checksum"] = checksum,
            ["Entries"] = JsonSerializer.SerializeToNode(entries), ["PreviousChecksum"] = null, ["Selection"] = stored
        }.ToJsonString();
    }

    private static void ReverseTimes(JsonObject values)
    {
        var reversed = values.Reverse().Select(pair => new KeyValuePair<string, JsonNode?>(pair.Key, pair.Value!.DeepClone())).ToArray();
        values.Clear();
        foreach (var pair in reversed) values.Add(pair.Key, pair.Value);
    }

    private static JsonNode Pack(JsonNode selection)
    {
        var raw = Encoding.UTF8.GetBytes(selection.ToJsonString());
        using var compressed = new MemoryStream();
        using (var compressor = new BrotliStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true)) compressor.Write(raw);
        return JsonSerializer.SerializeToNode(new { format = "jellyfin-helper-playlist-prediction", version = 1, decodedBytes = raw.Length, checksum = Convert.ToHexString(SHA256.HashData(raw)), payload = compressed.ToArray() })!;
    }

    private static JsonNode Decode(JsonNode packed)
    {
        using var input = new MemoryStream(Convert.FromBase64String(packed["payload"]!.GetValue<string>()));
        using var decoder = new BrotliStream(input, CompressionMode.Decompress);
        using var reader = new StreamReader(decoder);
        return JsonNode.Parse(reader.ReadToEnd())!;
    }

    private static string Digest(string text) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text)));

    private static RecommendationResult Selection(IEqualityComparer<string>? comparer = null)
    {
        var times = new Dictionary<string, DateTime>
        {
            ["Year"] = At.AddDays(-1), ["Overview"] = At.AddDays(-2),
            ["OriginalLanguage"] = At.AddDays(-3), ["CommunityRating"] = At.AddDays(-4)
        }.ToImmutableDictionary(comparer ?? StringComparer.Ordinal);
        return new RecommendationResult
        {
            UserId = Owner, GeneratedAt = At.AddMinutes(-1),
            Recommendations = [new()
            {
                ItemId = Title.LibraryId, TmdbId = Title.TmdbId, Name = "Observed anime title", ItemType = "Series", Score = .7468,
                ScoringFeatures = new CandidateFeatures { FeatureDerivationVersion = 3, GenreSimilarity = .7, HasRatingMetadata = false },
                TitleMetadata = new TitleMetadataSnapshot
                {
                    TmdbId = Title.TmdbId, MediaType = "tv", Source = "sonarr", FetchedAtUtc = At.AddDays(-1),
                    FieldFetchedAtUtc = times, Overview = new string('x', 20000), SourceGenres = ["Anime", "Adventure"],
                    ConflictingValues = ImmutableDictionary<string, ImmutableArray<string>>.Empty.Add("OriginalLanguage", ["ja", "en"]),
                    Credits = new() { TmdbId = Title.TmdbId, MediaType = "tv", Cast = new() { AcquiredAtUtc = At.AddDays(-2), Complete = true, People = [new() { Name = "Observed actor", Kind = PersonKind.Actor }] } }
                }
            }]
        };
    }

    private static void AssertSelection(RecommendationResult selection)
    {
        Assert.Equal(Owner, selection.UserId);
        Assert.Equal(At.AddMinutes(-1), selection.GeneratedAt);
        var item = Assert.Single(selection.Recommendations);
        Assert.Equal(.7468, item.Score);
        Assert.Equal(Title.LibraryId, item.ItemId);
        Assert.Equal(3, item.ScoringFeatures!.FeatureDerivationVersion);
        Assert.False(item.ScoringFeatures.HasRatingMetadata);
        Assert.Equal(At.AddDays(-1), item.TitleMetadata!.FieldFetchedAtUtc!["Year"]);
        Assert.Equal(20000, item.TitleMetadata.Overview!.Length);
        Assert.Equal(new[] { "ja", "en" }, item.TitleMetadata.ConflictingValues!["OriginalLanguage"]);
    }

    private sealed class Clock : TimeProvider
    {
        public override DateTimeOffset GetUtcNow() => new(At);
    }

    private sealed class FieldOrderComparer(bool reverse) : IEqualityComparer<string>
    {
        public bool Equals(string? first, string? second) => StringComparer.Ordinal.Equals(first, second);
        public int GetHashCode(string value) => reverse ? -value.Length : value.Length;
    }
}
