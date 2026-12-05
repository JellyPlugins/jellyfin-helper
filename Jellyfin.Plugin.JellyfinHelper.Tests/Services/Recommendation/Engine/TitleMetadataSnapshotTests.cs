using System.Collections.Immutable;
using System.Text.Json;
using Jellyfin.Plugin.JellyfinHelper.Configuration;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using MediaBrowser.Controller.Entities.TV;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Recommendation.Engine;

/// <summary>Typed metadata, provider field names, immutability and unknown-versus-empty semantics.</summary>
public sealed class TitleMetadataSnapshotTests
{
    [Fact]
    public void SeerrDetailsPreserveStructuredMetadataAndStableKeywordIds()
    {
        var detail = JsonSerializer.Deserialize<SeerrMediaDetailResponse>("""
            {"id":123,"genres":[{"id":16,"name":"Animation"}],"keywords":[{"id":42,"name":"anime"}],
             "originalLanguage":"ja","originCountry":["JP"],"type":"Scripted",
             "productionCountries":[{"iso_3166_1":"JP","name":"Japan"}],"overview":"Synopsis"}
            """)!;
        var now = DateTime.UtcNow;
        var snapshot = TitleMetadataSnapshot.FromDetail(detail, "tv", now);
        Assert.Equal(123, snapshot.TmdbId);
        Assert.Equal("tv", snapshot.MediaType);
        Assert.Equal([16], snapshot.GenreIds!.Value);
        Assert.Equal([42], snapshot.KeywordIds!.Value);
        Assert.Equal(["anime"], snapshot.Keywords!.Value);
        Assert.Equal(new ProviderKeyword(42, "anime"), Assert.Single(snapshot.KeywordReferences!.Value));
        Assert.Equal("ja", snapshot.OriginalLanguage);
        Assert.Equal("Scripted", snapshot.SeriesType);
        Assert.Equal(["JP"], snapshot.OriginCountries!.Value);
        Assert.Equal(["JP"], snapshot.ProductionCountries!.Value);
        Assert.Equal("Synopsis", snapshot.Overview);
        Assert.Equal(now, snapshot.FetchedAtUtc);
        Assert.Equal("seerr", snapshot.Source);
        detail.Keywords![0].Name = "changed";
        Assert.Equal("anime", Assert.Single(snapshot.Keywords!.Value));
    }

    [Theory]
    [InlineData("{}", false)]
    [InlineData("{\"genres\":[],\"keywords\":[]}", true)]
    public void MissingMetadataIsNotConfusedWithKnownEmptyMetadata(string json, bool known)
    {
        var snapshot = TitleMetadataSnapshot.FromDetail(JsonSerializer.Deserialize<SeerrMediaDetailResponse>(json)!, "movie", DateTime.UtcNow);
        Assert.Equal(known, snapshot.GenreIds.HasValue);
        Assert.Equal(known, snapshot.Keywords.HasValue);
        Assert.Equal(known, snapshot.KeywordIds.HasValue);
        Assert.Null(snapshot.OriginCountries);
        Assert.Null(snapshot.ProductionCountries);
    }

    [Fact]
    public void SnapshotRoundTripsWithoutLosingNullableImmutableMetadata()
    {
        var original = new TitleMetadataSnapshot { TmdbId = 123, MediaType = "tv", KeywordIds = [42], Keywords = ImmutableArray<string>.Empty, FetchedAtUtc = DateTime.UtcNow };
        var restored = JsonSerializer.Deserialize<TitleMetadataSnapshot>(JsonSerializer.Serialize(original))!;
        Assert.Equal(original.TmdbId, restored.TmdbId);
        Assert.Equal(original.KeywordIds!.Value, restored.KeywordIds!.Value);
        Assert.Empty(restored.Keywords!.Value);
        Assert.Null(restored.GenreIds);
    }

    [Fact]
    public void ActualSeerrExternalIdsLinkTvdbOnlyMetadataWithoutChangingTheNativeItem()
    {
        var acquired = DateTime.UtcNow.AddMinutes(-1);
        var detail = JsonSerializer.Deserialize<SeerrMediaDetailResponse>("""
            {"id":123,"externalIds":{"tvdbId":456,"imdbId":"tt0012345"},"type":"Scripted"}
            """)!;
        var snapshot = TitleMetadataSnapshot.FromDetail(detail, "tv", acquired);
        Assert.Equal(456, snapshot.TvdbId);
        Assert.Equal("tt0012345", snapshot.ImdbId);

        var configuration = new PluginConfiguration
        {
            SeerrUrl = "https://seerr.example.test", SeerrApiKey = "seerr-test",
            SonarrInstances = [new ArrInstanceConfig { Url = "https://sonarr.example.test", ApiKey = "sonarr-test" }]
        };
        var cache = new TitleMetadataCache();
        cache.StoreSupplemental(configuration, new TitleMetadataSnapshot
        {
            TvdbId = 456, MediaType = "tv", SourceGenres = ["Animation"], AnimeHint = true, FetchedAtUtc = acquired
        }, new("sonarr", configuration.SonarrInstances[0].Url, configuration.SonarrInstances[0].ApiKey), null);
        cache.Store(configuration, snapshot);
        var linked = Assert.IsType<TitleMetadataSnapshot>(cache.Get(configuration, 0, "tv", 456));
        Assert.Equal(123, linked.TmdbId);
        Assert.True(linked.AnimeHint);
        Assert.Contains("Animation", linked.SourceGenres!.Value);
        var native = new Series { Id = Guid.NewGuid(), ProviderIds = new() { ["Tvdb"] = "456" } };
        Assert.Contains((123, "tv"), TitleProviderIdentity.ResolveTmdbKeys([native], cache, configuration, TestContext.Current.CancellationToken));
        Assert.False(native.ProviderIds.ContainsKey("Tmdb"));
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("{\"externalIds\":null}")]
    [InlineData("{\"externalIds\":[]}")]
    [InlineData("{\"externalIds\":{\"tvdbId\":-1,\"imdbId\":\"nm123\"}}")]
    [InlineData("{\"externalIds\":{\"tvdbId\":\"456\",\"imdbId\":5}}")]
    [InlineData("{\"externalIds\":{\"tvdbId\":2147483648,\"imdbId\":\"bad\"}}")]
    public void AbsentOrMalformedExternalIdsCannotInventATitleBridge(string json)
    {
        var detail = JsonSerializer.Deserialize<SeerrMediaDetailResponse>(json)!;
        var snapshot = TitleMetadataSnapshot.FromDetail(detail, "tv", DateTime.UtcNow);
        Assert.Equal(0, snapshot.TvdbId);
        Assert.Null(snapshot.ImdbId);
    }

    [Fact]
    public void ExternalTitleIdsStayTypedAndKeepTheirOriginalAcquisitionThroughPartialRefreshes()
    {
        var configuration = new PluginConfiguration { SeerrUrl = "https://seerr.example.test", SeerrApiKey = "seerr-test" };
        var acquired = DateTime.UtcNow.AddDays(-2);
        var detail = JsonSerializer.Deserialize<SeerrMediaDetailResponse>("""{"id":123,"externalIds":{"tvdbId":456,"imdbId":"TT0012345"}}""")!;
        var cache = new TitleMetadataCache();
        cache.Store(configuration, TitleMetadataSnapshot.FromDetail(detail, "tv", acquired));
        cache.Store(configuration, TitleMetadataSnapshot.FromDetail(new SeerrMediaDetailResponse { Id = 123, Overview = "new synopsis" }, "tv", DateTime.UtcNow.AddMinutes(-1)));
        var restored = Assert.IsType<TitleMetadataSnapshot>(cache.Get(configuration, 0, "tv", 456));
        Assert.Equal("tt0012345", restored.ImdbId);
        Assert.Equal(acquired, restored.FieldFetchedAtUtc![nameof(TitleMetadataSnapshot.TvdbId)]);
        Assert.Equal(acquired, restored.FieldFetchedAtUtc[nameof(TitleMetadataSnapshot.ImdbId)]);
        var movie = TitleMetadataSnapshot.FromDetail(detail, "movie", acquired);
        Assert.Equal(0, movie.TvdbId);
        Assert.Equal("tt0012345", movie.ImdbId);
        Assert.Null(cache.Get(configuration, 0, "movie", 456));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NativeLifecycleIsAuthoritativeButMissingStatesCanUseCurrentSameTitleMetadata(bool nativeKnown)
    {
        var series = new Series { Id = Guid.NewGuid(), ProviderIds = new() { ["Tvdb"] = "456" } };
        if (nativeKnown) series.Status = MediaBrowser.Model.Entities.SeriesStatus.Continuing;
        var metadata = new TitleMetadataSnapshot { TmdbId = 123, TvdbId = 456, MediaType = "tv", SeriesLifecycle = "Ended", FetchedAtUtc = DateTime.UtcNow.AddMinutes(-1) };
        Assert.Equal(nativeKnown ? "Continuing" : "Ended", ContentAffinityResolver.ResolveSeriesStatus(series, metadata));
        Assert.Equal(nativeKnown ? "Continuing" : null, ContentAffinityResolver.ResolveSeriesStatus(series, metadata with { TvdbId = 999 }));
        Assert.Equal(nativeKnown ? "Continuing" : null, ContentAffinityResolver.ResolveSeriesStatus(series, metadata with { FetchedAtUtc = DateTime.UtcNow.AddDays(1) }));
        Assert.Null(ContentAffinityResolver.ResolveSeriesStatus(new MediaBrowser.Controller.Entities.Movies.Movie(), metadata));
        Assert.Null(series.EndDate);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, 31)]
    [InlineData(false, -1)]
    public void SeriesLifecycleTrainingAndServingUseTheSameDatedSameTitleEvidence(bool nativeKnown, int ageDays)
    {
        var now = DateTime.UtcNow;
        var series = new Series { Id = Guid.NewGuid(), ProviderIds = new() { ["Tmdb"] = "123", ["Tvdb"] = "456" } };
        if (nativeKnown) series.Status = MediaBrowser.Model.Entities.SeriesStatus.Continuing;
        var acquired = ageDays == 0 ? now.AddMinutes(-1) : now.AddDays(-ageDays);
        var metadata = new TitleMetadataSnapshot { TmdbId = 123, TvdbId = 456, MediaType = "tv", SeriesLifecycle = "Ended", FetchedAtUtc = acquired };
        var row = new Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory.WatchedItemInfo
        {
            ItemId = series.Id, ItemType = "Series", TmdbId = 123, SeriesTmdbId = 123,
            Played = true, LastPlayedDate = now, Genres = ["Drama"],
            SeriesStatus = ContentAffinityResolver.ResolveSeriesStatus(series), TitleMetadata = metadata,
            ScoringMetadata = TitleScoringMetadataSnapshot.Capture(series, now.AddTicks(-1))
        };
        var profile = new Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory.UserWatchProfile { UserId = Guid.NewGuid(), WatchedItems = [row] };
        var expected = EngineConstants.ComputeSeriesCompletability(true, ContentAffinityResolver.ResolveSeriesStatus(series, metadata), false);
        var trained = Assert.Single(Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.Training.TrainingDataBuilder.BuildExamples([], [profile], TestContext.Current.CancellationToken).Examples);
        Assert.Equal(expected, trained.Features.SeriesCompletability);
        Assert.Equal("Ended", metadata.SeriesLifecycle);
        Assert.Null(series.EndDate);
        Assert.Equal(nativeKnown ? "Continuing" : null, row.SeriesStatus);
    }
}
