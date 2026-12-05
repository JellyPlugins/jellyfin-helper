using System.Collections.Immutable;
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
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Recommendation.Playlist;

/// <summary>Storage-only compaction preserves exact dated predictions, rejects corrupt/bomb payloads and still reads legacy receipts.</summary>
public sealed class PlaylistPredictionCodecTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RichPredictionRoundTripsWithoutChangingAnyInputAndFitsTheOriginalPhysicalBudget(bool journal)
    {
        var selection = RichSelection();
        var original = JsonSerializer.Serialize(selection, JsonDefaults.Options);
        var options = journal ? PlaylistPredictionCodec.JournalOptions : PlaylistPredictionCodec.HistoryOptions;
        var packed = JsonSerializer.Serialize(selection, options);
        Assert.Contains("jellyfin-helper-playlist-prediction", packed, StringComparison.Ordinal);
        Assert.True(Encoding.UTF8.GetByteCount(original) > Encoding.UTF8.GetByteCount(packed));
        var restored = JsonSerializer.Deserialize<RecommendationResult>(packed, options)!;
        Assert.Equal(original, JsonSerializer.Serialize(restored, JsonDefaults.Options));
        Assert.Equal(original, JsonSerializer.Serialize(selection, JsonDefaults.Options));
        Assert.Equal(selection.GeneratedAt, restored.GeneratedAt);
        Assert.Equal(selection.Recommendations[0].ScoringFeatures!.ToVector(), restored.Recommendations[0].ScoringFeatures!.ToVector());
        Assert.False(restored.Recommendations[0].ScoringFeatures!.HasRatingMetadata);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LegacyAndSmallPredictionsKeepTheirReadablePlainShape(bool smallMetadata)
    {
        var selection = new RecommendationResult { UserId = Guid.NewGuid(), GeneratedAt = new DateTime(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc), Recommendations = [new() { ItemId = Guid.NewGuid(), Score = .4 }] };
        if (smallMetadata) selection.Recommendations[0].TitleMetadata = new() { TmdbId = 1, FetchedAtUtc = selection.GeneratedAt.AddDays(-1), Source = "legacy" };
        var legacy = JsonSerializer.Serialize(selection, JsonDefaults.Options);
        var restored = JsonSerializer.Deserialize<RecommendationResult>(legacy, PlaylistPredictionCodec.HistoryOptions)!;
        Assert.Equal(legacy, JsonSerializer.Serialize(restored, JsonDefaults.Options));
        var plain = JsonSerializer.Serialize(selection, PlaylistPredictionCodec.JournalOptions);
        Assert.DoesNotContain("\"format\"", plain, StringComparison.Ordinal);
        Assert.Equal(legacy, plain);
        Assert.Equal(JsonSerializer.Serialize(selection), JsonSerializer.Serialize(selection, PlaylistPredictionCodec.HistoryOptions));
        Assert.Null(JsonSerializer.Deserialize<RecommendationResult>("null", PlaylistPredictionCodec.JournalOptions));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BulkEvidenceOnlyInFeaturesOrNumericReplayStillUsesLosslessBoundedStorage(bool numericOnly)
    {
        var selection = RichSelection();
        var item = selection.Recommendations[0];
        item.Credits = null;
        item.TitleMetadata = null;
        if (numericOnly)
        {
            item.ScoringFeatures!.Credits = null;
            item.ScoringMetadata = new TitleScoringMetadataSnapshot
            {
                SourceItemId = item.ItemId, AcquiredAtUtc = selection.GeneratedAt,
                SupplementalEvidence = new TitleMetadataSnapshot
                {
                    TmdbId = 7, Source = "combined", FetchedAtUtc = selection.GeneratedAt.AddDays(-1),
                    SourceObservations = Enumerable.Range(0, 128).Select(index => new TitleMetadataSnapshot
                    {
                        TmdbId = 7, Year = 2020, CommunityRating = 8, Source = "observed-source-" + index,
                        ObservationScope = "independently-captured-source-scope-" + index, FetchedAtUtc = selection.GeneratedAt.AddDays(-index - 1)
                    }).ToImmutableArray()
                }
            };
        }

        var original = JsonSerializer.Serialize(selection, JsonDefaults.Options);
        var packed = JsonSerializer.Serialize(selection, PlaylistPredictionCodec.JournalOptions);
        Assert.Contains("jellyfin-helper-playlist-prediction", packed, StringComparison.Ordinal);
        var restored = JsonSerializer.Deserialize<RecommendationResult>(packed, PlaylistPredictionCodec.JournalOptions);
        Assert.Equal(original, JsonSerializer.Serialize(restored, JsonDefaults.Options));
    }

    [Theory]
    [InlineData("format")]
    [InlineData("version")]
    [InlineData("missing-payload")]
    [InlineData("empty-payload")]
    [InlineData("packed-limit")]
    [InlineData("negative-length")]
    [InlineData("decoded-limit")]
    [InlineData("checksum")]
    [InlineData("truncated")]
    [InlineData("trailing")]
    [InlineData("short-length")]
    [InlineData("long-length")]
    [Trait("Category", "Security")]
    public void DamagedPackedEvidenceCannotBecomeAReadablePrediction(string damage)
    {
        var packet = JsonNode.Parse(JsonSerializer.Serialize(RichSelection(), PlaylistPredictionCodec.JournalOptions))!.AsObject();
        var data = Convert.FromBase64String(packet["payload"]!.GetValue<string>());
        switch (damage)
        {
            case "format": packet["format"] = "unrecognized"; break;
            case "version": packet["version"] = 2; break;
            case "missing-payload": packet["payload"] = null; break;
            case "empty-payload": packet["payload"] = ""; break;
            case "packed-limit": packet["payload"] = Convert.ToBase64String(new byte[(2 * 1024 * 1024) + 1]); break;
            case "negative-length": packet["decodedBytes"] = -1; break;
            case "decoded-limit": packet["decodedBytes"] = PlaylistPredictionCodec.MaximumDecodedBytes + 1; break;
            case "checksum": packet["checksum"] = new string('0', 64); break;
            case "truncated": packet["payload"] = Convert.ToBase64String(data[..^1]); break;
            case "trailing": packet["payload"] = Convert.ToBase64String(data.Concat(new byte[] { 42 }).ToArray()); break;
            case "short-length": packet["decodedBytes"] = packet["decodedBytes"]!.GetValue<int>() - 1; break;
            case "long-length": packet["decodedBytes"] = packet["decodedBytes"]!.GetValue<int>() + 1; break;
        }

        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<RecommendationResult>(packet.ToJsonString(), PlaylistPredictionCodec.JournalOptions));
    }

    [Theory]
    [InlineData("[]")]
    [InlineData("42")]
    [InlineData("\"not an object\"")]
    public void NonObjectPredictionRootsAreSchemaFailures(string json)
        => Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<RecommendationResult>(json, PlaylistPredictionCodec.HistoryOptions));

    [Theory]
    [InlineData("null")]
    [InlineData("{broken")]
    public void AValidCompressionChecksumCannotAuthorizeMissingOrMalformedJson(string body)
    {
        var decoded = Encoding.UTF8.GetBytes(body);
        using var compressed = new MemoryStream();
        using (var writer = new BrotliStream(compressed, CompressionLevel.SmallestSize, leaveOpen: true)) writer.Write(decoded);
        var packet = JsonSerializer.Serialize(new { format = "jellyfin-helper-playlist-prediction", version = 1, decodedBytes = decoded.Length, checksum = Convert.ToHexString(SHA256.HashData(decoded)), payload = compressed.ToArray() });
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<RecommendationResult>(packet, PlaylistPredictionCodec.HistoryOptions));
    }

    [Fact]
    public void DecodedEvidenceRemainsBoundedBeforeCompressionAndNoInputIsTrimmed()
    {
        var selection = RichSelection();
        var metadata = selection.Recommendations[0].TitleMetadata!;
        selection.Recommendations[0].TitleMetadata = metadata with { Overview = new string('x', PlaylistPredictionCodec.MaximumDecodedBytes) };
        Assert.Throws<IOException>(() => JsonSerializer.Serialize(selection, PlaylistPredictionCodec.JournalOptions));
        Assert.Equal(PlaylistPredictionCodec.MaximumDecodedBytes, selection.Recommendations[0].TitleMetadata!.Overview!.Length);
    }

    [Fact]
    public void IncompressibleMetadataCannotGrowThePackedStoreWithoutBound()
    {
        var selection = RichSelection();
        selection.Recommendations[0].TitleMetadata = selection.Recommendations[0].TitleMetadata! with { Overview = Convert.ToBase64String(RandomNumberGenerator.GetBytes((2 * 1024 * 1024) + (256 * 1024))) };
        Assert.Throws<IOException>(() => JsonSerializer.Serialize(selection, PlaylistPredictionCodec.HistoryOptions));
        Assert.NotNull(selection.Recommendations[0].TitleMetadata!.Overview);
    }

    [Fact]
    public void GenericMutableDtosAreReencodedAndNeverBorrowStalePreparedPayloads()
    {
        var selection = RichSelection();
        var prepared = PlaylistPredictionCodec.Capture(selection).ForStorage();
        var first = JsonSerializer.Serialize(selection, PlaylistPredictionCodec.JournalOptions);
        selection.Recommendations[0].Name = "different actual prediction";
        var second = JsonSerializer.Serialize(selection, PlaylistPredictionCodec.JournalOptions);
        Assert.NotEqual(first, second);
        Assert.Equal("different actual prediction", JsonSerializer.Deserialize<RecommendationResult>(second, PlaylistPredictionCodec.JournalOptions)!.Recommendations[0].Name);
        Assert.NotEqual(selection.Recommendations[0].Name, prepared.CloneSelection().Recommendations[0].Name);
        var readBack = JsonSerializer.Deserialize<RecommendationResult>(first, PlaylistPredictionCodec.JournalOptions)!;
        readBack.Recommendations[0].Score = .01;
        var rewritten = JsonSerializer.Serialize(readBack, PlaylistPredictionCodec.HistoryOptions);
        Assert.Equal(.01, JsonSerializer.Deserialize<RecommendationResult>(rewritten, PlaylistPredictionCodec.HistoryOptions)!.Recommendations[0].Score);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    [Trait("Category", "Security")]
    public void UndatedStoredPredictionsCannotBorrowTheDtosCurrentClock(bool packed)
    {
        var selection = RichSelection();
        var original = JsonSerializer.SerializeToNode(selection, JsonDefaults.Options)!;
        original.AsObject().Remove("generatedAt");
        var json = original.ToJsonString();
        if (packed)
        {
            var raw = Encoding.UTF8.GetBytes(json);
            using var compressed = new MemoryStream();
            using (var compressor = new BrotliStream(compressed, CompressionLevel.Optimal, leaveOpen: true)) compressor.Write(raw);
            json = JsonSerializer.Serialize(new { format = "jellyfin-helper-playlist-prediction", version = 1, decodedBytes = raw.Length, checksum = Convert.ToHexString(SHA256.HashData(raw)), payload = compressed.ToArray() });
        }

        var restored = JsonSerializer.Deserialize<RecommendationResult>(json, PlaylistPredictionCodec.JournalOptions)!;
        Assert.Equal(DateTime.MinValue, restored.GeneratedAt);
        Assert.False(PlaylistExposureHistory.IsReadableSelection(selection.UserId, restored));
        var receipt = new PlaylistExposureHistory.Publication(Guid.NewGuid(), selection.GeneratedAt, [], [], restored);
        Assert.Throws<ArgumentException>(() => new PlaylistExposureHistory().ReplayPublished(selection.UserId, receipt));
    }

    [Fact]
    public void APartlyNullRichSelectionRemainsUnreadableAndCannotAuthorizePublication()
    {
        var original = RichSelection();
        var selection = new RecommendationResult { UserId = original.UserId, GeneratedAt = original.GeneratedAt, Recommendations = [null!, original.Recommendations[0]] };
        var json = JsonSerializer.Serialize(selection, PlaylistPredictionCodec.JournalOptions);
        var restored = JsonSerializer.Deserialize<RecommendationResult>(json, PlaylistPredictionCodec.JournalOptions)!;
        Assert.False(PlaylistExposureHistory.IsReadableSelection(original.UserId, restored));
        Assert.Throws<ArgumentException>(() => new PlaylistExposureHistory().ReplayPublished(original.UserId, new(Guid.NewGuid(), original.GeneratedAt, [], [], restored)));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void LargeStoredNullRecommendationsRemainUnreadableWithoutBreakingReceiptLoading(bool journal, bool contrasts)
    {
        var original = RichSelection();
        var stored = JsonSerializer.SerializeToNode(original, JsonDefaults.Options)!;
        if (contrasts) stored["trainingContrasts"] = stored["recommendations"]!.DeepClone();
        stored["recommendations"] = null;
        stored["userName"] = new string('x', 20 * 1024);
        var options = journal ? PlaylistPredictionCodec.JournalOptions : PlaylistPredictionCodec.HistoryOptions;
        var prepared = JsonSerializer.Deserialize<PlaylistPredictionCodec.PreparedPrediction>(stored.ToJsonString(), options)!;
        Assert.False(prepared.IsReadable(original.UserId));
        var rewritten = JsonSerializer.Serialize(prepared.ForStorage(), options);
        var restored = JsonSerializer.Deserialize<RecommendationResult>(rewritten, options)!;
        Assert.Null(restored.Recommendations);
        Assert.Equal(original.GeneratedAt, restored.GeneratedAt);
        Assert.Equal(contrasts, restored.TrainingContrasts is not null);
        var receipt = new PlaylistExposureHistory.Publication(Guid.NewGuid(), original.GeneratedAt, [], []) { Prediction = prepared };
        Assert.Throws<ArgumentException>(() => new PlaylistExposureHistory().ReplayPublished(original.UserId, receipt));
    }

    private static RecommendationResult RichSelection()
    {
        var at = new DateTime(2026, 12, 3, 12, 0, 0, DateTimeKind.Utc);
        var id = Guid.NewGuid();
        var credits = new CreditMetadataSnapshot
        {
            SourceItemId = id, TmdbId = 7,
            Cast = new() { AcquiredAtUtc = at.AddDays(-2), Complete = true, People = Enumerable.Range(0, 160).Select(index => new PersonCredit { Name = "Originally captured person " + index, Kind = PersonKind.Actor, Identities = [new("tmdb", (index + 1).ToString(System.Globalization.CultureInfo.InvariantCulture))], BillingWeight = 1.0 / (index + 1) }).ToImmutableArray() },
            Crew = new() { AcquiredAtUtc = at.AddDays(-3), Complete = true, People = [] }, ProductionCountries = ["JP"], CountriesAcquiredAtUtc = at.AddDays(-4)
        };
        return new RecommendationResult
        {
            UserId = Guid.NewGuid(), GeneratedAt = at,
            Recommendations = [new() { ItemId = id, ItemType = "Movie", Score = .8, Credits = credits, ScoringFeatures = new CandidateFeatures { FeatureDerivationVersion = 3, GenreSimilarity = .8, Credits = credits, HasRatingMetadata = false }, TitleMetadata = new() { TmdbId = 7, Source = "seerr", FetchedAtUtc = at.AddDays(-1), Credits = credits } }]
        };
    }
}
