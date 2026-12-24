using System.Collections.Immutable;
using System.IO.Abstractions;
using System.IO.Abstractions.TestingHelpers;
using System.Text.Json;
using Jellyfin.Plugin.JellyfinHelper.Configuration;
using Jellyfin.Plugin.JellyfinHelper.Services;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Model.Configuration;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Recommendation.Engine;

/// <summary>Bounded cache, stale fallback, retry throttling, configuration isolation and optional persistence.</summary>
public sealed class TitleMetadataCacheTests
{
    private readonly Clock _clock = new();
    private readonly PluginConfiguration _config = new() { SeerrUrl = "https://seerr.example.test", SeerrApiKey = "encrypted-test-key" };

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void TlsPartitionRejectsRelabeledAcquisitionsAndRetainsSamePolicyFieldsAndOriginalTimes(bool initialSkip)
    {
        _config.SeerrSkipCertificateValidation = initialSkip;
        var cache = new TitleMetadataCache(clock: _clock);
        var acquired = _clock.Now.AddMinutes(-1);
        var stored = cache.Store(_config, new TitleMetadataSnapshot
        {
            TmdbId = 77, GenreIds = [28], Keywords = ["original-theme"], CommunityRating = 8, FetchedAtUtc = acquired
        }, null)!;
        var initialBytes = cache.CaptureStatistics().SerializedBytes;
        var originalScope = stored.ObservationScope;
        Assert.Equal(acquired, stored.FieldFetchedAtUtc![nameof(TitleMetadataSnapshot.Keywords)]);
        Assert.Equal(8, cache.Get(_config, 77, "movie")!.CommunityRating);
        _config.SeerrSkipCertificateValidation = !initialSkip;
        Assert.NotEqual(originalScope, TitleMetadataCache.SeerrScope(_config, null));
        Assert.Null(cache.Get(_config, 77, "movie"));
        Assert.Null(cache.CurrentProjection(_config, stored, null));
        Assert.Null(cache.Store(_config, stored, null));
        Assert.Equal(initialBytes, cache.CaptureStatistics().SerializedBytes);
        _config.SeerrSkipCertificateValidation = initialSkip;
        var restored = cache.Get(_config, 77, "movie")!;
        Assert.Equal(originalScope, restored.ObservationScope);
        Assert.Equal(acquired, restored.FieldFetchedAtUtc![nameof(TitleMetadataSnapshot.Keywords)]);
        Assert.Equal(28, Assert.Single(restored.GenreIds!.Value));
        Assert.Equal("original-theme", Assert.Single(restored.Keywords!.Value));
        Assert.Equal(8, restored.CommunityRating);
        Assert.Equal(initialBytes, cache.CaptureStatistics().SerializedBytes);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("en")]
    public void CapturedProducerScopeAndLookupDoNotRereadLanguageAfterConfigurationChanges(string? language)
    {
        var serverConfig = new ServerConfiguration { PreferredMetadataLanguage = language! };
        var manager = new Mock<IServerConfigurationManager>();
        var reads = 0;
        manager.SetupGet(value => value.Configuration).Returns(() => { reads++; return serverConfig; });
        var cache = new TitleMetadataCache(manager.Object, clock: _clock);
        _config.RadarrInstances = [new() { Url = "https://radarr.example.test", ApiKey = "radarr-test-key" }];
        _config.SonarrInstances = [new() { Url = "https://sonarr.example.test", ApiKey = "sonarr-test-key" }];
        var capturedLanguage = cache.MetadataLanguage;
        var reference = _clock.Now;
        var capturedScope = cache.ProducerScope(_config, capturedLanguage);
        cache.Store(_config, new() { TmdbId = 77, CommunityRating = 8, FetchedAtUtc = reference }, capturedLanguage);
        serverConfig.PreferredMetadataLanguage = "de";
        _clock.Now = reference.AddDays(31);
        cache.Store(_config, new() { TmdbId = 77, CommunityRating = 4, FetchedAtUtc = _clock.Now }, "de");

        Assert.Equal(capturedScope, cache.ProducerScope(_config, capturedLanguage));
        Assert.Equal(8, cache.GetForLanguage(_config, 77, "movie", 0, null, capturedLanguage, reference)!.CommunityRating);
        Assert.Null(cache.GetForLanguage(_config, 77, "movie", 0, null, "de", reference));
        Assert.Equal(1, reads);
        Assert.NotEqual(capturedScope, cache.ProducerScope(_config));
        Assert.Equal(2, reads);
        Assert.Equal(4, cache.Get(_config, 77, "movie")!.CommunityRating);
    }

    [Fact]
    public void CapturedProjectionUsesCapturedClockBeforeExpiryAndAliasQualification()
    {
        var cache = new TitleMetadataCache(clock: _clock);
        var acquired = _clock.Now;
        cache.Store(_config, new TitleMetadataSnapshot { TmdbId = 77, TvdbId = 123, MediaType = "tv", Keywords = ["theme"], CommunityRating = 8, FetchedAtUtc = acquired });
        var stored = cache.Get(_config, 77, "tv", 123);
        var reference = acquired.AddDays(30).AddSeconds(-1);
        _clock.Now = acquired.AddDays(31);
        Assert.Null(cache.GetForLanguage(_config, 0, "tv", 123, null, null));
        var captured = cache.GetForLanguage(_config, 0, "tv", 123, null, null, reference);
        Assert.Equal(77, captured!.TmdbId);
        Assert.Equal(8, captured.CommunityRating);
        Assert.Equal("theme", Assert.Single(captured.Keywords!.Value));
        Assert.Equal(8, cache.CurrentProjection(_config, stored, null, reference)!.CommunityRating);
        Assert.Null(cache.CurrentProjection(_config, stored, null));
        Assert.Null(cache.GetForLanguage(_config, 0, "tv", 123, null, "de", reference));
        Assert.Null(cache.GetForLanguage(_config, 0, "movie", 123, null, null, reference));
    }

    [Fact]
    public void CapturedLookupKeepsOlderFieldWitnessesFromALaterPartialCacheUpdate()
    {
        var cache = new TitleMetadataCache(clock: _clock);
        var reference = _clock.Now;
        cache.Store(_config, new() { TmdbId = 77, Keywords = ["captured"], FetchedAtUtc = reference.AddMinutes(-1) });
        _clock.Now = reference.AddSeconds(1);
        cache.Store(_config, new() { TmdbId = 77, Overview = "later synopsis", FetchedAtUtc = _clock.Now });
        var stored = cache.Get(_config, 77, "movie");
        var captured = cache.GetForLanguage(_config, 77, "movie", 0, null, null, reference);
        Assert.Equal("captured", Assert.Single(captured!.Keywords!.Value));
        Assert.Null(captured.Overview);
        Assert.Equal("captured", Assert.Single(cache.CurrentProjection(_config, stored, null, reference)!.Keywords!.Value));
    }

    [Fact]
    public void InheritingAnAliasOnlyPrimaryKeepsTheActualNativeLinkTimeInsteadOfRenewingOrDroppingItsWitness()
    {
        _config.SonarrInstances = [new() { Url = "https://sonarr.example.test", ApiKey = "sonarr-key" }];
        var source = new MetadataSourceScope("sonarr", _config.SonarrInstances[0].Url, _config.SonarrInstances[0].ApiKey);
        var cache = new TitleMetadataCache(clock: _clock);
        var linked = _clock.Now;
        cache.StoreSupplemental(_config, new TitleMetadataSnapshot { TvdbId = 123, MediaType = "tv", Year = 2010, FetchedAtUtc = linked }, source, null);
        var mapped = cache.Get(_config, 77, "tv", 123)!;
        _clock.Now = linked.AddDays(1);
        var later = new TitleMetadataSnapshot { TvdbId = 123, MediaType = "tv", Overview = "later partial response", Source = mapped.Source, ObservationScope = mapped.ObservationScope, FetchedAtUtc = _clock.Now };
        var reconciled = TitleMetadataCache.ReconcileSourceObservations([mapped, later], _clock.Now)!;
        Assert.Equal(77, reconciled.TmdbId);
        Assert.Equal(linked, reconciled.FieldFetchedAtUtc![nameof(TitleMetadataSnapshot.TmdbId)]);
        Assert.Equal("later partial response", reconciled.Overview);
        Assert.Equal(linked, mapped.FieldFetchedAtUtc![nameof(TitleMetadataSnapshot.TmdbId)]);
    }

    [Fact]
    public void AFullPrimaryCacheRejectsSupplementsWithoutEvictionUntilAnExpiredCacheEntryCanReleaseCapacity()
    {
        _config.SonarrInstances = [new() { Url = "https://sonarr.example.test", ApiKey = "sonarr-key" }];
        var source = new MetadataSourceScope("sonarr", _config.SonarrInstances[0].Url, _config.SonarrInstances[0].ApiKey);
        var cache = new TitleMetadataCache(clock: _clock);
        for (var id = 1; id <= 4096; id++) cache.Store(_config, DiagnosticObservation(id, _clock.Now));
        var before = cache.CaptureStatistics();
        Assert.Equal(4096, before.Entries);
        var incoming = new TitleMetadataSnapshot { TmdbId = 10_000, MediaType = "tv", SourceGenres = ["Drama"], FetchedAtUtc = _clock.Now };
        Assert.Null(cache.StoreSupplemental(_config, incoming, source, null));
        Assert.Equal(before.Entries, cache.CaptureStatistics().Entries);
        Assert.Equal(before.Evictions, cache.CaptureStatistics().Evictions);
        Assert.Equal(before.CapacityRejections + 1, cache.CaptureStatistics().CapacityRejections);
        Assert.NotNull(cache.Get(_config, 1, "tv"));

        _clock.Now = _clock.Now.AddDays(31);
        Assert.NotNull(cache.StoreSupplemental(_config, incoming with { FetchedAtUtc = _clock.Now }, source, null));
        Assert.Equal(4096, cache.CaptureStatistics().Entries);
        Assert.Equal(1, cache.CaptureStatistics().SupplementalEntries);
        Assert.Equal(before.Evictions + 1, cache.CaptureStatistics().Evictions);
        Assert.Equal("Drama", Assert.Single(cache.Get(_config, incoming.TmdbId, "tv")!.SourceGenres!.Value));
    }

    [Fact]
    public void UpdatingAnExistingObservationUnderTheByteBudgetCannotEvictItsOwnKeyOrCorruptCacheAccounting()
    {
        var cache = new TitleMetadataCache(clock: _clock);
        var overview = new string('x', 64 * 1024);
        for (var id = 1; id <= 300; id++) cache.Store(_config, Snapshot() with { TmdbId = id, Overview = overview });
        var before = cache.CaptureStatistics();
        Assert.True(before.Evictions > 0);
        Assert.NotNull(cache.Get(_config, 300, "movie"));
        _clock.Now = _clock.Now.AddMinutes(1);
        var updatedOverview = new string('x', 240 * 1024);

        cache.Store(_config, Snapshot() with { TmdbId = 300, Overview = updatedOverview });

        var after = cache.CaptureStatistics();
        Assert.Equal(updatedOverview, cache.Get(_config, 300, "movie")!.Overview);
        Assert.True(after.Evictions > before.Evictions);
        Assert.Equal(before.Entries - (after.Evictions - before.Evictions), after.Entries);
        Assert.Equal(before.CapacityRejections, after.CapacityRejections);
        Assert.InRange(after.SerializedBytes, 1, 16 * 1024 * 1024);
        Assert.Equal(0, after.SupplementalEntries);
    }

    [Theory]
    [InlineData("none")]
    [InlineData("cast")]
    [InlineData("crew")]
    public void LegacyObservationDiagnosticsKeepMissingAndIncompleteCreditsUnknownAndUseTheOriginalFallbackTimes(string credits)
    {
        var files = new MockFileSystem();
        var path = Path.GetFullPath("legacy-diagnostic-fields.json");
        var acquired = _clock.Now.AddDays(-8);
        CreditMetadataSnapshot? captured = null;
        if (credits != "none")
        {
            captured = new CreditMetadataSnapshot
            {
                TmdbId = 77,
                Cast = credits == "cast" ? new CreditField { People = [], Complete = false, AcquiredAtUtc = acquired } : null,
                Crew = credits == "crew" ? new CreditField { People = [], Complete = false, AcquiredAtUtc = acquired } : null
            };
        }

        var raw = new TitleMetadataSnapshot
        {
            TmdbId = 77, SourceGenres = [], Year = 2010, CommunityRating = 0, FetchedAtUtc = acquired,
            Credits = captured
        };
        var key = TitleMetadataCache.SeerrScope(_config, null) + ":movie:77";
        files.AddFile(path, JsonSerializer.Serialize(new Dictionary<string, TitleMetadataSnapshot> { [key] = raw }, JsonDefaults.Options));
        var cache = new TitleMetadataCache(fileSystem: files, cachePath: path, clock: _clock);
        var coverage = cache.CaptureObservationCoverage(_config);
        Assert.Equal(1, coverage.ActiveObservations);
        var genre = Assert.Single(coverage.Fields, field => field.Field == nameof(TitleMetadataSnapshot.GenreIds));
        Assert.Equal(1, genre.KnownOrExplicitlyEmpty);
        Assert.Equal(1, genre.StaleWithinFallback);
        Assert.All(coverage.Fields.Where(field => field.Field is "Cast" or "Crew"), field => Assert.Equal(0, field.KnownOrExplicitlyEmpty + field.Expired));
        Assert.Equal(acquired, raw.FetchedAtUtc);
        Assert.Null(raw.FieldFetchedAtUtc);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ACurrentNativeAliasBridgeCannotBackdateTheProviderIdentityUsedForHistoricalNumerics(bool originalLinkAvailable)
    {
        _config.SonarrInstances = [new() { Url = "https://sonarr.example.test", ApiKey = "sonarr-key" }];
        var source = new MetadataSourceScope("sonarr", _config.SonarrInstances[0].Url, _config.SonarrInstances[0].ApiKey);
        var cache = new TitleMetadataCache(clock: _clock);
        var cutoff = _clock.Now.AddDays(-1);
        cache.StoreSupplemental(_config, new TitleMetadataSnapshot
        {
            TvdbId = 123, MediaType = "tv", Year = 2010, CommunityRating = 8, FetchedAtUtc = _clock.Now,
            FieldFetchedAtUtc = ImmutableDictionary<string, DateTime>.Empty
                .Add(nameof(TitleMetadataSnapshot.TvdbId), originalLinkAvailable ? cutoff.AddDays(-1) : _clock.Now)
                .Add(nameof(TitleMetadataSnapshot.Year), cutoff.AddDays(-1))
                .Add(nameof(TitleMetadataSnapshot.CommunityRating), cutoff.AddDays(-1))
        }, source, null);
        var mapped = Assert.IsType<TitleMetadataSnapshot>(cache.Get(_config, 77, "tv", 123));
        var captured = new TitleScoringMetadataSnapshot { SourceItemId = Guid.NewGuid(), IsSeries = true, TmdbId = 77, TvdbId = 123, AcquiredAtUtc = _clock.Now }.WithSupplement(mapped);
        Assert.Equal(2010, captured.ObservedYear(_clock.Now));
        Assert.Equal(8f, captured.ObservedCommunityRating(_clock.Now));
        Assert.Equal(originalLinkAvailable ? 2010 : null, captured.ObservedYear(cutoff));
        Assert.Equal(originalLinkAvailable ? 8f : null, captured.ObservedCommunityRating(cutoff));
        Assert.Equal(_clock.Now, captured.AcquiredAtUtc);
    }

    [Fact]
    public void ANewAliasCannotEraseOlderVerifiedNumericsOrLendItsUnverifiedHistoricalRatingToThem()
    {
        _config.SonarrInstances = [new() { Url = "https://sonarr.example.test", ApiKey = "sonarr-key" }];
        var source = new MetadataSourceScope("sonarr", _config.SonarrInstances[0].Url, _config.SonarrInstances[0].ApiKey);
        var cache = new TitleMetadataCache(clock: _clock);
        var cutoff = _clock.Now.AddDays(-1);
        cache.StoreSupplemental(_config, new TitleMetadataSnapshot { TmdbId = 77, TvdbId = 123, MediaType = "tv", Year = 2010, FetchedAtUtc = cutoff.AddDays(-1) }, source, null);
        cache.StoreSupplemental(_config, new TitleMetadataSnapshot
        {
            ImdbId = "tt1234567", MediaType = "tv", CommunityRating = 8, FetchedAtUtc = _clock.Now,
            FieldFetchedAtUtc = ImmutableDictionary<string, DateTime>.Empty.Add(nameof(TitleMetadataSnapshot.CommunityRating), cutoff.AddDays(-1))
        }, source, null);
        var mapped = cache.Get(_config, 77, "tv", 123, "tt1234567");
        var native = new TitleScoringMetadataSnapshot
        {
            SourceItemId = Guid.NewGuid(), IsSeries = true, TmdbId = 77, TvdbId = 123, ImdbId = "tt1234567", AcquiredAtUtc = _clock.Now
        }.WithSupplement(mapped);
        Assert.Equal(8f, native.ObservedCommunityRating(_clock.Now));
        Assert.Equal(2010, native.ObservedYear(cutoff));
        Assert.Null(native.ObservedCommunityRating(cutoff));
        Assert.Equal(cutoff.AddDays(-1), native.SupplementalYearAtUtc);
    }

    [Fact]
    public void ObservationDiagnosticsDistinguishFreshStaleExpiredAndExplicitlyEmptyEvidenceWithoutChangingTheCache()
    {
        var cache = new TitleMetadataCache(clock: _clock);
        cache.Store(_config, DiagnosticObservation(1, _clock.Now));
        cache.Store(_config, DiagnosticObservation(2, _clock.Now.AddDays(-8)));
        cache.Store(_config, DiagnosticObservation(3, _clock.Now.AddDays(-29)));
        _clock.Now = _clock.Now.AddDays(2);
        var before = cache.CaptureStatistics();
        var stamp = cache.CaptureExclusionStamp();

        var coverage = cache.CaptureObservationCoverage(_config);

        Assert.Equal(3, coverage.ActiveObservations);
        Assert.Equal(11, coverage.Fields.Count);
        Assert.All(coverage.Fields, field =>
        {
            Assert.Equal(2, field.KnownOrExplicitlyEmpty);
            Assert.Equal(1, field.StaleWithinFallback);
            Assert.Equal(1, field.Expired);
        });
        Assert.Equal(before, cache.CaptureStatistics());
        Assert.Equal(stamp, cache.CaptureExclusionStamp());
        Assert.Equal(0, Assert.IsType<TitleMetadataSnapshot>(cache.Get(_config, 1, "tv")).CommunityRating);
    }

    [Fact]
    public void ObservationDiagnosticsUseEachFieldsOriginalTimeAndNeverCountInvalidValuesAsKnown()
    {
        var cache = new TitleMetadataCache(clock: _clock);
        var metadata = DiagnosticObservation(1, _clock.Now) with
        {
            GenreIds = null, SourceGenres = [], Year = 0, PremiereDate = DateTime.MinValue,
            SeriesLifecycle = "unrecognized", OriginalLanguage = "en",
            FieldFetchedAtUtc = ImmutableDictionary<string, DateTime>.Empty
                .Add(nameof(TitleMetadataSnapshot.SourceGenres), _clock.Now.AddDays(-8))
                .Add(nameof(TitleMetadataSnapshot.Keywords), _clock.Now.AddDays(-8))
                .Add(nameof(TitleMetadataSnapshot.OriginalLanguage), _clock.Now.AddDays(-29)),
            Credits = new CreditMetadataSnapshot
            {
                TmdbId = 1, MediaType = "tv",
                Cast = new CreditField { People = [], Complete = true, AcquiredAtUtc = _clock.Now.AddDays(-8) },
                Crew = new CreditField { People = [], Complete = true, AcquiredAtUtc = _clock.Now.AddDays(-29) }
            }
        };
        cache.Store(_config, metadata);
        _clock.Now = _clock.Now.AddDays(2);

        var fields = cache.CaptureObservationCoverage(_config).Fields.ToDictionary(field => field.Field);

        foreach (var field in new[] { nameof(TitleMetadataSnapshot.GenreIds), nameof(TitleMetadataSnapshot.Keywords), "Cast" })
        {
            Assert.Equal(1, fields[field].KnownOrExplicitlyEmpty);
            Assert.Equal(1, fields[field].StaleWithinFallback);
            Assert.Equal(0, fields[field].Expired);
        }

        foreach (var field in new[] { nameof(TitleMetadataSnapshot.OriginalLanguage), "Crew" })
        {
            Assert.Equal(0, fields[field].KnownOrExplicitlyEmpty);
            Assert.Equal(1, fields[field].Expired);
        }

        foreach (var field in new[] { nameof(TitleMetadataSnapshot.Year), nameof(TitleMetadataSnapshot.PremiereDate), nameof(TitleMetadataSnapshot.SeriesLifecycle) })
        {
            Assert.Equal(0, fields[field].KnownOrExplicitlyEmpty);
            Assert.Equal(0, fields[field].Expired);
        }

        Assert.Equal(1, fields[nameof(TitleMetadataSnapshot.CommunityRating)].KnownOrExplicitlyEmpty);
        Assert.Equal(0, fields[nameof(TitleMetadataSnapshot.CommunityRating)].StaleWithinFallback);
        Assert.Equal(metadata.Credits.Crew!.AcquiredAtUtc, _clock.Now.AddDays(-31));
    }

    [Fact]
    public void ObservationDiagnosticsRespectCurrentCredentialsLanguageAndWithdrawnSources()
    {
        var serverConfig = new ServerConfiguration { PreferredMetadataLanguage = "en" };
        var server = new Mock<IServerConfigurationManager>();
        server.SetupGet(value => value.Configuration).Returns(serverConfig);
        _config.RadarrInstances = [new() { Url = "https://radarr.example.test", ApiKey = "arr-key" }];
        _config.TraktSourcingEnabled = true;
        var cache = new TitleMetadataCache(server.Object, clock: _clock) { TraktMetadataAvailable = _ => true };
        cache.Store(_config, DiagnosticObservation(1, _clock.Now));
        cache.StoreSupplemental(_config, DiagnosticObservation(2, _clock.Now), new("radarr", _config.RadarrInstances[0].Url, _config.RadarrInstances[0].ApiKey), "en");
        cache.StoreSupplemental(_config, DiagnosticObservation(3, _clock.Now), new("trakt", "https://api.trakt.tv", "public-metadata"), null);
        Assert.Equal(3, cache.CaptureObservationCoverage(_config).ActiveObservations);

        serverConfig.PreferredMetadataLanguage = "de";
        Assert.Equal(1, cache.CaptureObservationCoverage(_config).ActiveObservations);
        serverConfig.PreferredMetadataLanguage = "en";
        _config.SeerrApiKey = "replacement-key";
        _config.RadarrInstances = [];
        Assert.Equal(1, cache.CaptureObservationCoverage(_config).ActiveObservations);
        _config.TraktSourcingEnabled = false;
        var withdrawn = cache.CaptureObservationCoverage(_config);
        Assert.Equal(0, withdrawn.ActiveObservations);
        Assert.All(withdrawn.Fields, field => Assert.Equal(0, field.KnownOrExplicitlyEmpty + field.StaleWithinFallback + field.Expired));
        Assert.Equal(3, cache.CaptureStatistics().Entries);
    }

    [Fact]
    public void SimklMetadataIsFoundInAnyLanguageWhileSimklIsOnAndAvailable()
    {
        var serverConfig = new ServerConfiguration { PreferredMetadataLanguage = "en" };
        var server = new Mock<IServerConfigurationManager>();
        server.SetupGet(value => value.Configuration).Returns(serverConfig);
        var available = true;
        var cache = new TitleMetadataCache(server.Object, clock: _clock) { SimklMetadataAvailable = _ => available };
        var off = cache.ProducerScope(_config);
        var observation = DiagnosticObservation(3, _clock.Now) with { ImdbId = "tt0112159" };
        Assert.Null(cache.StoreSupplemental(_config, observation, TitleMetadataCache.SimklSource, null));

        _config.SimklSourcingEnabled = true;
        var stored = cache.StoreSupplemental(_config, observation, TitleMetadataCache.SimklSource, null);

        Assert.Equal("simkl", stored!.Source);
        Assert.NotEqual(off, cache.ProducerScope(_config));
        foreach (var language in new[] { "en", "de" })
        {
            serverConfig.PreferredMetadataLanguage = language;
            Assert.Equal("tt0112159", cache.Get(_config, 3, observation.MediaType)!.ImdbId);
            Assert.NotNull(cache.CurrentProjection(_config, stored, language));
            Assert.Equal(1, cache.CaptureObservationCoverage(_config).ActiveObservations);
        }

        serverConfig.PreferredMetadataLanguage = "en";
        available = false;
        Assert.Equal(off, cache.ProducerScope(_config));
        Assert.Null(cache.CurrentProjection(_config, stored, "en"));
        available = true;
        _config.SimklSourcingEnabled = false;
        Assert.Equal(off, cache.ProducerScope(_config));
        Assert.Null(cache.Get(_config, 3, observation.MediaType));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void IdentityRejectedLookupsCountExactlyOneMissWhetherTheConflictIsWithinOrAcrossProviders(bool differentProviders)
    {
        _config.SonarrInstances = [new() { Url = "https://sonarr.example.test", ApiKey = "sonarr-key" }];
        _config.TraktSourcingEnabled = true;
        var cache = new TitleMetadataCache(clock: _clock) { TraktMetadataAvailable = _ => true };
        var sonarr = new MetadataSourceScope("sonarr", _config.SonarrInstances[0].Url, _config.SonarrInstances[0].ApiKey);
        cache.StoreSupplemental(_config, DiagnosticObservation(123, _clock.Now) with { TvdbId = 456 }, sonarr, null);
        cache.StoreSupplemental(_config, DiagnosticObservation(999, _clock.Now) with { TvdbId = 456 }, differentProviders ? new("trakt", "https://api.trakt.tv", "public-metadata") : sonarr, null);
        var before = cache.CaptureStatistics().Activity;

        Assert.Null(cache.Get(_config, 0, "tv", 456));

        var rejected = cache.CaptureStatistics().Activity;
        Assert.Equal(before.Misses + 1, rejected.Misses);
        Assert.Equal(before.Hits, rejected.Hits);
        Assert.Equal(123, cache.Get(_config, 123, "tv", 456)!.TmdbId);
        Assert.Equal(rejected.Hits + 1, cache.CaptureStatistics().Activity.Hits);
        Assert.Equal(rejected.Misses, cache.CaptureStatistics().Activity.Misses);
    }

    private static TitleMetadataSnapshot DiagnosticObservation(int id, DateTime acquiredAtUtc) => new()
    {
        TmdbId = id, MediaType = "tv", GenreIds = [], Keywords = [], ProductionCompanies = [],
        OriginalLanguage = "en", ProductionCountries = [], SeriesLifecycle = "Ended", Year = 2001,
        CommunityRating = 0, PremiereDate = new DateTime(2001, 1, 1, 0, 0, 0, DateTimeKind.Utc), FetchedAtUtc = acquiredAtUtc,
        Credits = new CreditMetadataSnapshot
        {
            TmdbId = id, MediaType = "tv",
            Cast = new CreditField { People = [], Complete = true, AcquiredAtUtc = acquiredAtUtc },
            Crew = new CreditField { People = [], Complete = true, AcquiredAtUtc = acquiredAtUtc }
        }
    };

    [Fact]
    public void LargeSupplementalCatalogCannotEvictRichPrimaryMetadata()
    {
        _config.RadarrInstances = [new ArrInstanceConfig { Url = "https://radarr.example.test", ApiKey = "arr-key" }];
        var source = new MetadataSourceScope("radarr", _config.RadarrInstances[0].Url, _config.RadarrInstances[0].ApiKey);
        var cache = new TitleMetadataCache(clock: _clock);
        cache.Store(_config, Snapshot() with { Keywords = ["irreplaceable original keyword"], FetchedAtUtc = _clock.Now.AddDays(-1) });
        for (var id = 1; id <= 5000; id++)
        {
            cache.StoreSupplemental(_config, new TitleMetadataSnapshot { TmdbId = id, MediaType = "movie", SourceGenres = ["Drama"], Overview = "narrow ARR observation", FetchedAtUtc = _clock.Now }, source, null);
        }

        var retained = Assert.IsType<TitleMetadataSnapshot>(cache.Get(_config, 123, "movie"));
        Assert.Equal("irreplaceable original keyword", Assert.Single(retained.Keywords!.Value));
        Assert.Equal(_clock.Now.AddDays(-1), retained.FieldFetchedAtUtc![nameof(TitleMetadataSnapshot.Keywords)]);
    }

    [Fact]
    public void OversizedIndividualObservationCannotReplacePreviouslyPersistedGoodMetadata()
    {
        var files = new MockFileSystem();
        var path = Path.GetFullPath("bounded-title-admission.json");
        var cache = new TitleMetadataCache(fileSystem: files, cachePath: path, clock: _clock);
        cache.Store(_config, Snapshot() with { Overview = "original complete metadata" });
        Assert.True(cache.Save());
        var acquired = _clock.Now;
        _clock.Now = _clock.Now.AddMinutes(1);
        cache.Store(_config, Snapshot() with { Overview = new string('x', 300 * 1024) });
        Assert.Equal("original complete metadata", cache.Get(_config, 123, "movie")!.Overview);
        Assert.Equal(acquired, cache.Get(_config, 123, "movie")!.FieldFetchedAtUtc![nameof(TitleMetadataSnapshot.Overview)]);
        Assert.True(cache.Save());
        Assert.Equal("original complete metadata", new TitleMetadataCache(fileSystem: files, cachePath: path, clock: _clock).Get(_config, 123, "movie")!.Overview);
    }

    [Fact]
    public void RejectedCorrectedIdentityCannotKeepServingTheOldIncompatibleAliases()
    {
        var cache = new TitleMetadataCache(clock: _clock);
        cache.Store(_config, new TitleMetadataSnapshot { TmdbId = 123, TvdbId = 456, MediaType = "tv", Keywords = ["old title"], FetchedAtUtc = _clock.Now });
        _clock.Now = _clock.Now.AddMinutes(1);
        cache.Store(_config, new TitleMetadataSnapshot { TmdbId = 123, TvdbId = 789, MediaType = "tv", Overview = new string('x', 300 * 1024), FetchedAtUtc = _clock.Now });
        Assert.Null(cache.Get(_config, 0, "tv", 456));
        Assert.Null(cache.Get(_config, 123, "tv"));
        Assert.InRange(cache.CaptureStatistics().SerializedBytes, 0, 16 * 1024 * 1024);
        Assert.Equal(1, cache.CaptureStatistics().CapacityRejections);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MalformedProviderArraysDoNotBecomeConfirmedEmptyMetadata(bool missing)
    {
        var detail = new Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery.SeerrMediaDetailResponse
        {
            Id = 77,
            Genres = missing ? null : [null!], Keywords = missing ? null : [null!],
            OriginCountry = missing ? null : [null!], ProductionCountries = missing ? null : [null!]
        };
        var captured = TitleMetadataSnapshot.FromDetail(detail, "movie", DateTime.UtcNow);
        Assert.Null(captured.GenreIds);
        Assert.Null(captured.KeywordIds);
        Assert.Null(captured.Keywords);
        Assert.Null(captured.KeywordReferences);
        Assert.Null(captured.OriginCountries);
        Assert.Null(captured.ProductionCountries);
        detail.Genres = [];
        detail.Keywords = [];
        detail.OriginCountry = [];
        detail.ProductionCountries = [];
        var empty = TitleMetadataSnapshot.FromDetail(detail, "movie", DateTime.UtcNow);
        Assert.Empty(empty.GenreIds!.Value);
        Assert.Empty(empty.Keywords!.Value);
        Assert.Empty(empty.OriginCountries!.Value);
        Assert.Empty(empty.ProductionCountries!.Value);
    }

    [Fact]
    public void AnInvalidSourceObservationListCannotCrashProjectionOrResurrectTheContainerFields()
    {
        var snapshot = new TitleMetadataSnapshot { TmdbId = 77, Keywords = ["unverified container"], FetchedAtUtc = DateTime.UtcNow, SourceObservations = [null!] };
        Assert.Null(TitleMetadataMerger.Combine([snapshot]));
        Assert.Null(TitleMetadataMerger.CombineCurrentObservations([snapshot], DateTime.UtcNow));
        Assert.Null(snapshot.At(DateTime.UtcNow));
        Assert.Equal(new[] { "unverified container" }, snapshot.Keywords!.Value);
    }

    [Fact]
    public void IncompleteRecentMetadataCanRefreshAgainButRetainsTheAdmissionCooldownAndCompleteFieldTimes()
    {
        var cache = new TitleMetadataCache();
        cache.Store(_config, new TitleMetadataSnapshot { TmdbId = 77, GenreIds = [], FetchedAtUtc = DateTime.UtcNow.AddHours(-1) });
        Assert.True(cache.TryBeginRefresh(_config, 77, "movie"));
        Assert.False(cache.TryBeginRefresh(_config, 77, "movie"));
        var complete = TitleMetadataSnapshot.FromDetail(new Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery.SeerrMediaDetailResponse
        {
            Id = 78, Genres = [], Keywords = [], ProductionCompanies = [],
            Credits = new Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery.SeerrCredits { Cast = [], Crew = [] }
        }, "movie", DateTime.UtcNow.AddHours(-1));
        cache.Store(_config, complete);
        Assert.False(cache.TryBeginRefresh(_config, 78, "movie"));
        cache.Store(_config, complete with
        {
            TmdbId = 79, Credits = complete.Credits! with { TmdbId = 79 }, FetchedAtUtc = DateTime.UtcNow,
            FieldFetchedAtUtc = ImmutableDictionary<string, DateTime>.Empty.Add(nameof(TitleMetadataSnapshot.Keywords), DateTime.UtcNow.AddDays(-8))
        });
        Assert.Equal((79, "movie"), Assert.Single(cache.ReserveRefreshes(_config, [(77, "movie"), (78, "movie"), (79, "movie")], 1)));
    }

    [Fact]
    public void ANewerPartialContainerCannotOverwriteANewerIndividualFieldWithAnOlderProjection()
    {
        var now = DateTime.UtcNow;
        var cache = new TitleMetadataCache();
        cache.Store(_config, new TitleMetadataSnapshot { TmdbId = 77, GenreIds = [18], FetchedAtUtc = now.AddHours(-1) });
        cache.Store(_config, new TitleMetadataSnapshot
        {
            TmdbId = 77, GenreIds = [16], Keywords = ["new keyword"], FetchedAtUtc = now,
            FieldFetchedAtUtc = ImmutableDictionary<string, DateTime>.Empty.Add(nameof(TitleMetadataSnapshot.GenreIds), now.AddDays(-1))
        });
        var projected = Assert.IsType<TitleMetadataSnapshot>(cache.Get(_config, 77, "movie"));
        Assert.Equal(new[] { 18 }, projected.GenreIds!.Value);
        Assert.Equal(now.AddHours(-1), projected.FieldFetchedAtUtc![nameof(TitleMetadataSnapshot.GenreIds)]);
        Assert.Equal(new[] { "new keyword" }, projected.Keywords!.Value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HistoricalProjectionRetainsOlderFieldsAndOriginalTimesButNeverTheLaterObservation(bool independentSources)
    {
        var cutoff = DateTime.UtcNow.AddDays(-2);
        var old = new TitleMetadataSnapshot { TmdbId = 77, GenreIds = [18], Keywords = ["earlier story"], FetchedAtUtc = cutoff.AddDays(-1) };
        var later = old with { Keywords = ["later story"], FetchedAtUtc = cutoff.AddDays(1) };
        var combined = independentSources
            ? later with { SourceObservations = [old, later] }
            : later with { FieldFetchedAtUtc = ImmutableDictionary<string, DateTime>.Empty.Add(nameof(TitleMetadataSnapshot.GenreIds), old.FetchedAtUtc) };
        var row = new Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory.WatchedItemInfo { TitleMetadata = combined, Genres = ["Drama"], LocalGenres = [] };
        var historical = row.AtMetadataCutoff(cutoff);
        Assert.Equal(new[] { "Drama" }, historical.Genres);
        var metadata = Assert.IsType<TitleMetadataSnapshot>(historical.TitleMetadata);
        Assert.Equal(old.FetchedAtUtc, metadata.FetchedAtUtc);
        Assert.Equal(old.GenreIds, metadata.GenreIds);
        if (independentSources) Assert.Equal(old.Keywords, metadata.Keywords);
        else Assert.Null(metadata.Keywords);
        Assert.Same(combined, row.TitleMetadata);
        Assert.Equal(cutoff.AddDays(1), row.TitleMetadata.FetchedAtUtc);
        Assert.Null((old with { FetchedAtUtc = default, FieldFetchedAtUtc = null }).At(cutoff));
    }

    [Fact]
    public void HistoricalSourceOnlyGenresReplaceOnlyTheDerivedCurrentProjection()
    {
        var cutoff = _clock.Now.AddDays(-2);
        var old = new TitleMetadataSnapshot { TmdbId = 77, SourceGenres = ["Drama"], Source = "trakt", FetchedAtUtc = cutoff.AddDays(-1) };
        var later = old with { SourceGenres = ["Documentary"], FetchedAtUtc = cutoff.AddDays(1) };
        var metadata = TitleMetadataMerger.Combine([old, later])!;
        var row = new Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory.WatchedItemInfo { LocalGenres = [], Genres = ["Documentary"], TitleMetadata = metadata };
        var historical = row.AtMetadataCutoff(cutoff);
        Assert.Equal(new[] { "Drama" }, historical.Genres);
        Assert.Equal(old.FetchedAtUtc, historical.TitleMetadata!.FetchedAtUtc);
        Assert.Equal(new[] { "Drama" }, historical.TitleMetadata.SourceGenres!.Value);
        Assert.Equal(new[] { "Documentary" }, row.Genres);
        Assert.Same(metadata, row.TitleMetadata);
        Assert.Equal(cutoff.AddDays(1), later.FetchedAtUtc);
    }

    [Fact]
    public void HistoricalCutoffWithCreditsPreservesLegacyGenresWithoutProviderEvidence()
    {
        var metadata = new TitleMetadataSnapshot
        {
            TmdbId = 77, MediaType = "movie", FetchedAtUtc = DateTime.UtcNow,
            Credits = new CreditMetadataSnapshot { TmdbId = 77, MediaType = "movie", Crew = new CreditField { People = [], Complete = true, AcquiredAtUtc = DateTime.UtcNow } }
        };
        var row = new Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory.WatchedItemInfo { TitleMetadata = metadata, Genres = ["Drama"] };
        var historical = row.AtMetadataCutoff(DateTime.UtcNow);
        Assert.NotNull(historical.TitleMetadata);
        Assert.Equal(new[] { "Drama" }, historical.Genres);
    }

    [Theory]
    [InlineData("valid", true)]
    [InlineData("unscoped", false)]
    [InlineData("changed-source", false)]
    [InlineData("expired", false)]
    [InlineData("withdrawn", false)]
    public void ACacheMissDoesNotAuthorizeUnscopedExpiredOrWithdrawnAliasMetadata(string boundary, bool valid)
    {
        var cache = new TitleMetadataCache();
        _config.TraktSourcingEnabled = boundary != "withdrawn";
        var scope = TitleMetadataCache.SourceDigest(new("trakt", "https://api.trakt.tv", "public-metadata"), null);
        var incoming = new TitleMetadataSnapshot
        {
            TmdbId = 77, Source = "trakt", SourceGenres = ["Animation"], Keywords = ["preschool"],
            ObservationScope = boundary switch { "unscoped" => null, "changed-source" => "different", _ => scope },
            FetchedAtUtc = DateTime.UtcNow.AddDays(boundary == "expired" ? -31 : -1)
        };
        Assert.Null(cache.Get(_config, 77, "movie"));
        var projected = cache.CurrentProjection(_config, incoming, null);
        Assert.Equal(valid, projected is not null);
        if (valid) Assert.Same(incoming, projected);
        Assert.Equal(new[] { "preschool" }, incoming.Keywords!.Value);
    }

    [Fact]
    public void ProviderCreditFieldsExpireIndividuallyAndAnAllExpiredProjectionRemainsAnUnavailableCacheEntry()
    {
        var now = DateTime.UtcNow;
        var old = TitleMetadataSnapshot.FromDetail(new Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery.SeerrMediaDetailResponse
        {
            Id = 77, Credits = new Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery.SeerrCredits { Cast = [], Crew = [] }
        }, "movie", now.AddDays(-31));
        var current = old with
        {
            FetchedAtUtc = now,
            Credits = old.Credits! with { Crew = old.Credits.Crew! with { AcquiredAtUtc = now.AddHours(-1) } }
        };
        var projected = Assert.IsType<TitleMetadataSnapshot>(TitleMetadataCache.FreshProjection(current, now));
        Assert.Null(projected.Credits!.Cast);
        Assert.NotNull(projected.Credits.Crew);
        Assert.Equal(now.AddHours(-1), projected.Credits.Crew.AcquiredAtUtc);
        Assert.Equal(now.AddDays(-31), old.Credits!.Cast!.AcquiredAtUtc);
        var cache = new TitleMetadataCache();
        cache.Store(_config, old with { FetchedAtUtc = now });
        Assert.Null(cache.Get(_config, 77, "movie"));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    public void MergingMetadataIgnoresMissingAndUninitializedConflictArrays(int conflictShape)
    {
        var conflicts = conflictShape switch
        {
            0 => null,
            1 => ImmutableDictionary<string, ImmutableArray<string>>.Empty,
            2 => ImmutableDictionary<string, ImmutableArray<string>>.Empty.Add(nameof(TitleMetadataSnapshot.Overview), ["alternative synopsis"]),
            3 => ImmutableDictionary<string, ImmutableArray<string>>.Empty
                .Add(nameof(TitleMetadataSnapshot.OriginalLanguage), default)
                .Add(nameof(TitleMetadataSnapshot.SeriesType), default),
            4 => ImmutableDictionary<string, ImmutableArray<string>>.Empty
                .Add(nameof(TitleMetadataSnapshot.OriginalLanguage), [])
                .Add(nameof(TitleMetadataSnapshot.SeriesType), []),
            _ => throw new ArgumentOutOfRangeException(nameof(conflictShape))
        };
        var current = new TitleMetadataSnapshot
        {
            TmdbId = 123, MediaType = "tv", OriginalLanguage = "en", SeriesType = "Scripted",
            Source = "seerr", FetchedAtUtc = _clock.Now
        };
        var supplemental = current with { Source = "trakt", FetchedAtUtc = _clock.Now.AddMinutes(-1), ConflictingValues = conflicts };

        var merged = Assert.IsType<TitleMetadataSnapshot>(TitleMetadataMerger.CombineCurrentObservations([current, supplemental], _clock.Now));

        Assert.Equal("en", merged.OriginalLanguage);
        Assert.Equal("scripted", merged.SeriesType);
        Assert.Null(merged.ConflictingValues);
        Assert.Equal(_clock.Now, merged.FieldFetchedAtUtc![nameof(TitleMetadataSnapshot.OriginalLanguage)]);
        Assert.Equal(_clock.Now, merged.FieldFetchedAtUtc[nameof(TitleMetadataSnapshot.SeriesType)]);
        Assert.Equal(_clock.Now, merged.FetchedAtUtc);
        Assert.Contains(supplemental, merged.SourceObservations!.Value);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void AConflictInOneConsistentFieldDoesNotBreakTheOtherField(bool languageConflict)
    {
        var field = languageConflict ? nameof(TitleMetadataSnapshot.OriginalLanguage) : nameof(TitleMetadataSnapshot.SeriesType);
        ImmutableArray<string> values = languageConflict ? ["en", "ru"] : ["Scripted", "Documentary"];
        var current = new TitleMetadataSnapshot
        {
            TmdbId = 123, MediaType = "tv", OriginalLanguage = "en", SeriesType = "Scripted",
            Source = "seerr", FetchedAtUtc = _clock.Now
        };
        var supplemental = current with
        {
            Source = "trakt", FetchedAtUtc = _clock.Now.AddMinutes(-1),
            ConflictingValues = ImmutableDictionary<string, ImmutableArray<string>>.Empty.Add(field, values)
        };

        var merged = Assert.IsType<TitleMetadataSnapshot>(TitleMetadataMerger.WithSeerrObservation(current, supplemental, _clock.Now));

        Assert.Equal(languageConflict ? null : "en", merged.OriginalLanguage);
        Assert.Equal(languageConflict ? "scripted" : null, merged.SeriesType);
        Assert.Equal(values, merged.ConflictingValues![field]);
        // The conflict now carries its own acquisition time from the earliest conflicting observation.
        Assert.True(merged.FieldFetchedAtUtc!.ContainsKey(field));
        Assert.Equal(_clock.Now.AddMinutes(-1), merged.FieldFetchedAtUtc[field]);
        var consistentField = languageConflict ? nameof(TitleMetadataSnapshot.SeriesType) : nameof(TitleMetadataSnapshot.OriginalLanguage);
        Assert.Equal(_clock.Now, merged.FieldFetchedAtUtc[consistentField]);
        Assert.Equal(_clock.Now, merged.FetchedAtUtc);
        Assert.Contains(supplemental, merged.SourceObservations!.Value);

        var combinedAgain = Assert.IsType<TitleMetadataSnapshot>(TitleMetadataMerger.CombineCurrentObservations([merged, current], _clock.Now));
        Assert.Equal(merged.OriginalLanguage, combinedAgain.OriginalLanguage);
        Assert.Equal(merged.SeriesType, combinedAgain.SeriesType);
        Assert.Equal(values, combinedAgain.ConflictingValues![field]);
    }

    [Fact]
    public void SuppliedAliasesResolveTheirUniqueIntersectionEvenWhenNeitherAliasAloneIsUnique()
    {
        _config.SonarrInstances = [new ArrInstanceConfig { Url = "https://sonarr.example.test", ApiKey = "key" }];
        var source = new MetadataSourceScope("sonarr", "https://sonarr.example.test", "key");
        var cache = new TitleMetadataCache(clock: _clock);
        cache.StoreSupplemental(_config, new TitleMetadataSnapshot { TmdbId = 123, TvdbId = 456, ImdbId = "tt0000123", MediaType = "tv", FetchedAtUtc = _clock.Now }, source, null);
        cache.StoreSupplemental(_config, new TitleMetadataSnapshot { TmdbId = 999, TvdbId = 456, ImdbId = "tt0000999", MediaType = "tv", FetchedAtUtc = _clock.Now }, source, null);
        cache.StoreSupplemental(_config, new TitleMetadataSnapshot { TmdbId = 777, TvdbId = 888, ImdbId = "tt0000123", MediaType = "tv", FetchedAtUtc = _clock.Now }, source, null);
        Assert.Null(cache.Get(_config, 0, "tv", 456));
        Assert.Null(cache.Get(_config, 0, "tv", imdbId: "tt0000123"));
        Assert.Equal(123, cache.Get(_config, 0, "tv", 456, "tt0000123")!.TmdbId);
        Assert.Null(cache.Get(_config, 0, "tv", 456, "tt0000777"));
    }

    [Fact]
    public void ASecondVerifiedAliasDisambiguatesCompatibleClaimsWithoutInventingATmdbAnchor()
    {
        _config.SonarrInstances = [new ArrInstanceConfig { Url = "https://sonarr.example.test", ApiKey = "key" }];
        var source = new MetadataSourceScope("sonarr", "https://sonarr.example.test", "key");
        var cache = new TitleMetadataCache(clock: _clock);
        cache.StoreSupplemental(_config, new TitleMetadataSnapshot { TmdbId = 123, TvdbId = 456, ImdbId = "tt0000123", MediaType = "tv", FetchedAtUtc = _clock.Now }, source, null);
        cache.StoreSupplemental(_config, new TitleMetadataSnapshot { TmdbId = 999, TvdbId = 456, ImdbId = "tt0000999", MediaType = "tv", FetchedAtUtc = _clock.Now }, source, null);
        Assert.Null(cache.Get(_config, 0, "tv", 456));
        Assert.Equal(123, cache.Get(_config, 0, "tv", 456, "tt0000123")!.TmdbId);
        Assert.Equal(999, cache.Get(_config, 0, "tv", 456, "tt0000999")!.TmdbId);
        Assert.Null(cache.Get(_config, 0, "movie", 456, "tt0000123"));
    }

    [Fact]
    public void RejectedOlderIdentityCannotLeaveItsCopiedTmdbAnchorOnANewerAliasOnlyObservation()
    {
        var old = new TitleMetadataSnapshot { TmdbId = 123, TvdbId = 456, MediaType = "tv", FetchedAtUtc = _clock.Now.AddMinutes(-2), Overview = "old title" };
        var corrected = new TitleMetadataSnapshot { TvdbId = 789, MediaType = "tv", FetchedAtUtc = _clock.Now.AddMinutes(-1), OriginalLanguage = "en" };
        var result = TitleMetadataCache.ReconcileSourceObservations([old, corrected], _clock.Now)!;
        Assert.Equal(0, result.TmdbId);
        Assert.Equal(789, result.TvdbId);
        Assert.Null(result.Overview);
        Assert.Equal(123, TitleMetadataCache.ReconcileSourceObservations([old, corrected with { TvdbId = 456 }], _clock.Now)!.TmdbId);
    }

    [Fact]
    public void SeparateAliasesCannotReconcileContradictoryTitlesWithoutAnExactTmdbAnchor()
    {
        _config.SonarrInstances = [new ArrInstanceConfig { Url = "https://sonarr.example.test", ApiKey = "test-sonarr" }];
        var source = new MetadataSourceScope("sonarr", "https://sonarr.example.test", "test-sonarr");
        var cache = new TitleMetadataCache(clock: _clock);
        cache.StoreSupplemental(_config, new TitleMetadataSnapshot { TmdbId = 123, TvdbId = 456, MediaType = "tv", AnimeHint = true, FetchedAtUtc = _clock.Now }, source, null);
        cache.StoreSupplemental(_config, new TitleMetadataSnapshot { TmdbId = 999, ImdbId = "tt123456", MediaType = "tv", Overview = "different title", FetchedAtUtc = _clock.Now }, source, null);
        Assert.Null(cache.Get(_config, 0, "tv", 456, "tt123456"));
        var anchored = Assert.IsType<TitleMetadataSnapshot>(cache.Get(_config, 123, "tv", 456, "tt123456"));
        Assert.Equal(123, anchored.TmdbId);
        Assert.True(anchored.AnimeHint);
        Assert.Null(anchored.Overview);
    }

    [Theory]
    [InlineData(456)]
    [InlineData(789)]
    public void SameScopeReconciliationRejectsConflictingAliasesButRetainsCompatibleFields(int aliasTvdb)
    {
        _config.SonarrInstances = [new ArrInstanceConfig { Url = "https://sonarr.example.test", ApiKey = "test-sonarr" }];
        var scope = new MetadataSourceScope("sonarr", "https://sonarr.example.test", "test-sonarr");
        var cache = new TitleMetadataCache(clock: _clock);
        cache.StoreSupplemental(_config, new TitleMetadataSnapshot
        {
            TmdbId = 123, TvdbId = 456, MediaType = "tv", Overview = "exact title", FetchedAtUtc = _clock.Now.AddDays(-1)
        }, scope, null);
        cache.StoreSupplemental(_config, new TitleMetadataSnapshot
        {
            ImdbId = "tt123456", TvdbId = aliasTvdb, MediaType = "tv", AnimeHint = true, FetchedAtUtc = _clock.Now
        }, scope, null);
        var result = Assert.IsType<TitleMetadataSnapshot>(cache.Get(_config, 123, "tv", imdbId: "tt123456"));
        Assert.Equal(123, result.TmdbId);
        Assert.Equal(456, result.TvdbId);
        Assert.Equal("exact title", result.Overview);
        Assert.Equal(aliasTvdb == 456 ? true : null, result.AnimeHint);
    }

    [Fact]
    public void AliasOnlyLookupCannotResolveCrossProviderIdentityConflictsBySourcePriority()
    {
        _config.SonarrInstances = [new ArrInstanceConfig { Url = "https://sonarr.example.test", ApiKey = "test-sonarr" }];
        _config.TraktSourcingEnabled = true;
        var cache = new TitleMetadataCache(clock: _clock) { TraktMetadataAvailable = _ => true };
        cache.StoreSupplemental(_config, new TitleMetadataSnapshot { TmdbId = 123, TvdbId = 456, MediaType = "tv", AnimeHint = true, FetchedAtUtc = _clock.Now },
            new("sonarr", "https://sonarr.example.test", "test-sonarr"), null);
        cache.StoreSupplemental(_config, new TitleMetadataSnapshot { TmdbId = 999, TvdbId = 456, MediaType = "tv", OriginalLanguage = "en", FetchedAtUtc = _clock.Now },
            new("trakt", "https://api.trakt.tv", "public-metadata"), null);
        Assert.Null(cache.Get(_config, 0, "tv", 456));
        var exact = Assert.IsType<TitleMetadataSnapshot>(cache.Get(_config, 123, "tv", 456));
        Assert.Equal(123, exact.TmdbId);
        Assert.True(exact.AnimeHint);
        Assert.Null(exact.OriginalLanguage);
        Assert.Null(cache.Get(_config, 123, "movie", 456));
    }

    [Fact]
    public async Task JoiningAnOlderWriterCannotReportSuccessForANewerMetadataGeneration()
    {
        var fs = new Mock<IFileSystem>();
        var file = new Mock<IFile>();
        fs.SetupGet(value => value.File).Returns(file.Object);
        fs.SetupGet(value => value.Directory).Returns(new Mock<IDirectory>().Object);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        file.Setup(value => value.WriteAllText(It.IsAny<string>(), It.IsAny<string>())).Callback(() =>
        {
            started.TrySetResult();
            release.Wait(TestContext.Current.CancellationToken);
        });
        var cache = new TitleMetadataCache(fileSystem: fs.Object, cachePath: Path.GetFullPath("metadata-generation.json"), clock: _clock)
        {
            WaitTimeProvider = new Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures.ControlledWaitTimeProvider()
        };
        cache.Store(_config, Snapshot());
        var first = cache.SaveAsync(TestContext.Current.CancellationToken);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            cache.Store(_config, Snapshot() with { TmdbId = 999 });
            var second = cache.SaveAsync(TestContext.Current.CancellationToken);
            release.Set();
            Assert.True(await first);
            Assert.False(await second);
            Assert.True(await cache.SaveAsync(TestContext.Current.CancellationToken));
            file.Verify(value => value.WriteAllText(It.IsAny<string>(), It.Is<string>(json => json.Contains("999", StringComparison.Ordinal))), Times.Once);
            file.Verify(value => value.WriteAllText(It.IsAny<string>(), It.IsAny<string>()), Times.Exactly(2));
        }
        finally
        {
            release.Set();
            await first;
        }
    }

    [Fact]
    public void AmbiguousCurrentAliasInOneProviderCannotBeHiddenByAnUnambiguousOtherProvider()
    {
        _config.SonarrInstances = [new() { Url = "https://sonarr.example.test", ApiKey = "key" }];
        _config.TraktSourcingEnabled = true;
        var cache = new TitleMetadataCache(clock: _clock) { TraktMetadataAvailable = _ => true };
        var now = _clock.Now;
        var sonarr = new MetadataSourceScope("sonarr", "https://sonarr.example.test", "key");
        cache.StoreSupplemental(_config, new TitleMetadataSnapshot { TmdbId = 123, TvdbId = 456, MediaType = "tv", FetchedAtUtc = now }, sonarr, null);
        cache.StoreSupplemental(_config, new TitleMetadataSnapshot { TmdbId = 999, TvdbId = 456, MediaType = "tv", FetchedAtUtc = now.AddDays(-29) }, sonarr, null);
        cache.StoreSupplemental(_config, new TitleMetadataSnapshot { TmdbId = 123, TvdbId = 456, MediaType = "tv", FetchedAtUtc = now }, new("trakt", "https://api.trakt.tv", "public-metadata"), null);
        Assert.Null(cache.Get(_config, 0, "tv", 456));
        Assert.Equal(123, cache.Get(_config, 123, "tv", 456)!.TmdbId);
        _clock.Now = now.AddDays(2);
        Assert.Equal(123, cache.Get(_config, 0, "tv", 456)!.TmdbId);
    }

    [Fact]
    public void CurrentObservationReconciliationDoesNotLaunderOldFieldsAcrossAnIdentityCorrection()
    {
        var old = new TitleMetadataSnapshot { TmdbId = 123, TvdbId = 456, MediaType = "tv", OriginalLanguage = "ja", ObservationScope = "same", Source = "trakt", FetchedAtUtc = _clock.Now.AddMinutes(-2) };
        var corrected = old with { TvdbId = 789, OriginalLanguage = null, FetchedAtUtc = _clock.Now.AddMinutes(-1) };
        var result = TitleMetadataMerger.CombineCurrentObservations([old, corrected], _clock.Now)!;
        Assert.Equal(789, result.TvdbId);
        Assert.Null(result.OriginalLanguage);
        var compatible = TitleMetadataMerger.CombineCurrentObservations([old, corrected with { TvdbId = 456 }], _clock.Now)!;
        Assert.Equal("ja", compatible.OriginalLanguage);
    }

    [Fact]
    public void TypedIdsDoNotCollideAndReadsDoNotFetchOrRefresh()
    {
        var cache = new TitleMetadataCache(clock: _clock);
        cache.Store(_config, CompleteScoringSnapshot(_clock.Now));
        Assert.NotNull(cache.Get(_config, 123, "movie"));
        Assert.Null(cache.Get(_config, 123, "tv"));
        Assert.Null(cache.Get(_config, 0, "movie"));
        Assert.Null(cache.Get(_config, 123, "unknown"));
        Assert.False(cache.TryBeginRefresh(_config, 123, "movie"));
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(6, false)]
    [InlineData(7, true)]
    [InlineData(8, true)]
    [InlineData(29, true)]
    [InlineData(30, true)]
    [InlineData(31, true)]
    public void StaleMetadataIsRefreshableWithBoundedOutageFallback(int age, bool refresh)
    {
        var cache = new TitleMetadataCache(clock: _clock);
        cache.Store(_config, CompleteScoringSnapshot(_clock.Now.AddDays(-age)));
        Assert.Equal(age < 30, cache.Get(_config, 123, "movie") is not null);
        Assert.Equal(refresh, cache.TryBeginRefresh(_config, 123, "movie"));
    }

    [Fact]
    public void FailedRefreshRetriesAreThrottledAndCannotEraseLastGoodMetadata()
    {
        var cache = new TitleMetadataCache(clock: _clock);
        cache.Store(_config, Snapshot() with { FetchedAtUtc = _clock.Now.AddDays(-8) });
        Assert.True(cache.TryBeginRefresh(_config, 123, "movie"));
        Assert.False(cache.TryBeginRefresh(_config, 123, "movie"));
        Assert.NotNull(cache.Get(_config, 123, "movie"));
        _clock.Now = _clock.Now.AddMinutes(16);
        Assert.True(cache.TryBeginRefresh(_config, 123, "movie"));
        Assert.False(cache.TryBeginRefresh(_config, -1, "movie"));
        Assert.False(cache.TryBeginRefresh(_config, 123, "invalid"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ProviderUrlAndCredentialChangesCannotReuseAnotherContext(bool url)
    {
        var cache = new TitleMetadataCache(clock: _clock);
        cache.Store(_config, Snapshot());
        if (url) _config.SeerrUrl = "https://other.example.test";
        else _config.SeerrApiKey = "different-test-key";
        Assert.Null(cache.Get(_config, 123, "movie"));
        Assert.True(cache.TryBeginRefresh(_config, 123, "movie"));
    }

    [Fact]
    public void MetadataLanguageChangesInvalidateOnlyThatProviderContext()
    {
        var serverConfig = new ServerConfiguration { PreferredMetadataLanguage = "en" };
        var manager = new Mock<IServerConfigurationManager>();
        manager.SetupGet(value => value.Configuration).Returns(serverConfig);
        var cache = new TitleMetadataCache(manager.Object, clock: _clock);
        cache.Store(_config, Snapshot());
        serverConfig.PreferredMetadataLanguage = "de";
        Assert.Null(cache.Get(_config, 123, "movie"));
    }

    [Fact]
    public void PartialResponsesPreserveKnownFieldsButExplicitEmptyKeywordsClearThem()
    {
        var cache = new TitleMetadataCache(clock: _clock);
        cache.Store(_config, Snapshot() with { OriginalLanguage = "ja", SeriesType = "Scripted", OriginCountries = ["JP"], ProductionCountries = ["JP"], Overview = "known", GenreIds = [16], KeywordIds = [42] });
        cache.Store(_config, new TitleMetadataSnapshot { TmdbId = 123, FetchedAtUtc = _clock.Now, Keywords = [] });
        var stored = cache.Get(_config, 123, "movie")!;
        Assert.Empty(stored.Keywords!.Value);
        Assert.Equal("ja", stored.OriginalLanguage);
        Assert.Equal("Scripted", stored.SeriesType);
        Assert.Equal("JP", Assert.Single(stored.OriginCountries!.Value));
        Assert.Equal("JP", Assert.Single(stored.ProductionCountries!.Value));
        Assert.Equal("known", stored.Overview);
        Assert.Equal(16, Assert.Single(stored.GenreIds!.Value));
    }

    [Fact]
    public void InvalidFutureAndOlderSnapshotsDoNotReplaceGoodMetadata()
    {
        var cache = new TitleMetadataCache(clock: _clock);
        cache.Store(_config, Snapshot());
        cache.Store(_config, Snapshot() with { TmdbId = 0 });
        cache.Store(_config, Snapshot() with { MediaType = "invalid" });
        cache.Store(_config, Snapshot() with { FetchedAtUtc = _clock.Now.AddDays(1), Keywords = ["wrong"] });
        cache.Store(_config, Snapshot() with { FetchedAtUtc = _clock.Now.AddDays(-1), Keywords = ["old"] });
        Assert.Equal("anime", Assert.Single(cache.Get(_config, 123, "movie")!.Keywords!.Value));
    }

    [Fact]
    public void PersistenceRoundTripsWithoutSavingCredentialsAndCorruptionIsOptional()
    {
        var fs = new MockFileSystem();
        var path = Path.GetFullPath(Path.Join("metadata-cache-tests", "titles.json"));
        var cache = new TitleMetadataCache(fileSystem: fs, cachePath: path, clock: _clock);
        cache.Store(_config, Snapshot());
        Assert.True(cache.Save());
        Assert.DoesNotContain(_config.SeerrApiKey, fs.File.ReadAllText(path));
        Assert.NotNull(new TitleMetadataCache(fileSystem: fs, cachePath: path, clock: _clock).Get(_config, 123, "movie"));
        fs.File.WriteAllText(path, "not JSON");
        Assert.Null(new TitleMetadataCache(fileSystem: fs, cachePath: path, clock: _clock).Get(_config, 123, "movie"));
        Assert.False(new TitleMetadataCache().Save());
        Assert.False(new TitleMetadataCache(fileSystem: fs, cachePath: "relative.json").Save());
    }

    [Fact]
    public void CacheAndRetryBookkeepingAreBounded()
    {
        var cache = new TitleMetadataCache(clock: _clock);
        for (var i = 1; i <= 4097; i++)
        {
            cache.Store(_config, Snapshot() with { TmdbId = i, FetchedAtUtc = _clock.Now.AddSeconds(-4097 + i) });
            Assert.True(cache.TryBeginRefresh(_config, i, "tv"));
        }

        Assert.Null(cache.Get(_config, 1, "movie"));
        Assert.NotNull(cache.Get(_config, 4097, "movie"));
        Assert.True(cache.TryBeginRefresh(_config, 1, "tv"));
    }

    [Fact]
    public void PersistedFutureAndExpiredMetadataAreNotRestored()
    {
        var fs = new MockFileSystem();
        var path = Path.GetFullPath("invalid-titles.json");
        var cache = new TitleMetadataCache(fileSystem: fs, cachePath: path, clock: _clock);
        for (var id = 1; id <= 3; id++) cache.Store(_config, Snapshot() with { TmdbId = id });
        Assert.True(cache.Save());
        var records = JsonSerializer.Deserialize<Dictionary<string, TitleMetadataSnapshot>>(fs.File.ReadAllText(path), JsonDefaults.Options)!;
        var future = records.Single(pair => pair.Value.TmdbId == 1).Key;
        var expired = records.Single(pair => pair.Value.TmdbId == 2).Key;
        records[future] = records[future] with { FetchedAtUtc = _clock.Now.AddDays(1) };
        records[expired] = records[expired] with { FetchedAtUtc = _clock.Now.AddDays(-31) };
        records["missing-record"] = null!;
        records["invalid-title"] = Snapshot() with { TmdbId = 0 };
        fs.File.WriteAllText(path, JsonSerializer.Serialize(records));
        var restored = new TitleMetadataCache(fileSystem: fs, cachePath: path, clock: _clock);
        Assert.Null(restored.Get(_config, 1, "movie"));
        Assert.Null(restored.Get(_config, 2, "movie"));
        Assert.NotNull(restored.Get(_config, 3, "movie"));
        // Get also filters age; Save verifies Load itself did not retain the invalid records.
        Assert.True(restored.Save());
        Assert.Equal(3, Assert.Single(JsonSerializer.Deserialize<Dictionary<string, TitleMetadataSnapshot>>(fs.File.ReadAllText(path), JsonDefaults.Options)!).Value.TmdbId);
    }

    [Fact]
    public void PublicCacheOperationsRejectNullArguments()
    {
        var cache = new TitleMetadataCache();
        Assert.Throws<ArgumentNullException>(() => cache.Get(null!, 123, "movie"));
        Assert.Throws<ArgumentNullException>(() => cache.TryBeginRefresh(null!, 123, "movie"));
        Assert.Throws<ArgumentNullException>(() => cache.Store(null!, Snapshot()));
        Assert.Throws<ArgumentNullException>(() => cache.Store(_config, null!));
    }

    [Fact]
    public void PartialResponsesCannotRenewRetainedFieldsEvenAcrossPersistence()
    {
        var fs = new MockFileSystem();
        var path = Path.GetFullPath("partial-titles.json");
        var cache = new TitleMetadataCache(fileSystem: fs, cachePath: path, clock: _clock);
        var acquired = _clock.Now;
        cache.Store(_config, Snapshot() with { GenreIds = [16], KeywordIds = [42], KeywordReferences = [new(42, "anime")], OriginalLanguage = "ja", SeriesType = "Scripted", OriginCountries = ["JP"], ProductionCountries = ["JP"], Overview = "old synopsis" });
        foreach (var day in new[] { 8, 16, 24 })
        {
            _clock.Now = acquired.AddDays(day);
            cache.Store(_config, new TitleMetadataSnapshot { TmdbId = 123, GenreIds = [16], FetchedAtUtc = _clock.Now });
            Assert.Equal("anime", Assert.Single(cache.Get(_config, 123, "movie")!.Keywords!.Value));
            Assert.True(cache.Save());
            cache = new TitleMetadataCache(fileSystem: fs, cachePath: path, clock: _clock);
        }

        _clock.Now = acquired.AddDays(30);
        var expiredFields = cache.Get(_config, 123, "movie")!;
        Assert.Equal(16, Assert.Single(expiredFields.GenreIds!.Value));
        Assert.Null(expiredFields.Keywords);
        Assert.Null(expiredFields.KeywordIds);
        Assert.Null(expiredFields.KeywordReferences);
        Assert.Null(expiredFields.OriginalLanguage);
        Assert.Null(expiredFields.SeriesType);
        Assert.Null(expiredFields.OriginCountries);
        Assert.Null(expiredFields.ProductionCountries);
        Assert.Null(expiredFields.Overview);
        _clock.Now = acquired.AddDays(32);
        cache.Store(_config, new TitleMetadataSnapshot { TmdbId = 123, GenreIds = [16], FetchedAtUtc = _clock.Now });
        Assert.Null(cache.Get(_config, 123, "movie")!.Keywords);
        cache.Store(_config, Snapshot() with { Keywords = ["new evidence"] });
        Assert.Equal("new evidence", Assert.Single(cache.Get(_config, 123, "movie")!.Keywords!.Value));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExpiredTvdbPrimaryFallsThroughToTheCurrentTmdbObservation(bool onlyIdentityExpired)
    {
        _config.SonarrInstances = [new ArrInstanceConfig { Url = "https://sonarr.example.test", ApiKey = "test-sonarr" }];
        var source = new MetadataSourceScope("sonarr", "https://sonarr.example.test", "test-sonarr");
        var cache = new TitleMetadataCache(clock: _clock);
        cache.StoreSupplemental(_config, new TitleMetadataSnapshot
        {
            TvdbId = 456, MediaType = "tv", Overview = "expired", FetchedAtUtc = onlyIdentityExpired ? _clock.Now : _clock.Now.AddDays(-31),
            FieldFetchedAtUtc = onlyIdentityExpired ? ImmutableDictionary<string, DateTime>.Empty.Add(nameof(TitleMetadataSnapshot.TvdbId), _clock.Now.AddDays(-31)) : null
        }, source, null);
        cache.StoreSupplemental(_config, new TitleMetadataSnapshot { TmdbId = 123, TvdbId = 456, MediaType = "tv", Overview = "current", FetchedAtUtc = _clock.Now }, source, null);
        Assert.Equal("current", cache.Get(_config, 0, "tv", 456)!.Overview);
        cache.StoreSupplemental(_config, new TitleMetadataSnapshot { TmdbId = 999, TvdbId = 456, MediaType = "tv", Overview = "competing", FetchedAtUtc = _clock.Now }, source, null);
        Assert.Null(cache.Get(_config, 0, "tv", 456));
        Assert.Equal("current", cache.Get(_config, 123, "tv")!.Overview);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ExpiredObservationsOrIdentityFieldsDoNotKeepACurrentAliasAmbiguous(bool onlyIdentityExpires)
    {
        _config.SonarrInstances = [new ArrInstanceConfig { Url = "https://sonarr.example.test", ApiKey = "test-sonarr" }];
        var source = new MetadataSourceScope("sonarr", "https://sonarr.example.test", "test-sonarr");
        var cache = new TitleMetadataCache(clock: _clock);
        cache.StoreSupplemental(_config, new TitleMetadataSnapshot { TmdbId = 123, TvdbId = 456, MediaType = "tv", Overview = "older", FetchedAtUtc = _clock.Now.AddDays(-20) }, source, null);
        if (onlyIdentityExpires)
        {
            cache.StoreSupplemental(_config, new TitleMetadataSnapshot { TmdbId = 123, MediaType = "tv", Overview = "fresh metadata, old link", FetchedAtUtc = _clock.Now }, source, null);
        }

        cache.StoreSupplemental(_config, new TitleMetadataSnapshot { TmdbId = 999, TvdbId = 456, MediaType = "tv", Overview = "current", FetchedAtUtc = _clock.Now }, source, null);
        Assert.Null(cache.Get(_config, 0, "tv", 456));
        _clock.Now = _clock.Now.AddDays(11);
        Assert.Equal("current", cache.Get(_config, 0, "tv", 456)!.Overview);
        if (onlyIdentityExpires) Assert.Equal(0, cache.Get(_config, 123, "tv")!.TvdbId);
    }

    [Fact]
    public void ACurrentAliasPrimaryCannotHideCompetingClaimsButCompatibleObservationsCanComplementIt()
    {
        _config.SonarrInstances = [new ArrInstanceConfig { Url = "https://sonarr.example.test", ApiKey = "test-sonarr" }];
        var source = new MetadataSourceScope("sonarr", "https://sonarr.example.test", "test-sonarr");
        var cache = new TitleMetadataCache(clock: _clock);
        cache.StoreSupplemental(_config, new TitleMetadataSnapshot { TvdbId = 456, MediaType = "tv", SourceGenres = ["Drama"], FetchedAtUtc = _clock.Now.AddDays(-1) }, source, null);
        cache.StoreSupplemental(_config, new TitleMetadataSnapshot { TmdbId = 123, TvdbId = 456, MediaType = "tv", Overview = "current", FetchedAtUtc = _clock.Now }, source, null);
        var linked = cache.Get(_config, 0, "tv", 456)!;
        Assert.Equal(123, linked.TmdbId);
        Assert.Equal("current", linked.Overview);
        Assert.Equal("Drama", Assert.Single(linked.SourceGenres!.Value));
        cache.StoreSupplemental(_config, new TitleMetadataSnapshot { TmdbId = 999, TvdbId = 456, MediaType = "tv", Overview = "competing", FetchedAtUtc = _clock.Now }, source, null);
        Assert.Null(cache.Get(_config, 0, "tv", 456));
        Assert.Equal("current", cache.Get(_config, 123, "tv")!.Overview);
        Assert.Equal("competing", cache.Get(_config, 999, "tv")!.Overview);
    }

    [Fact]
    public void ByteBoundedAdmissionPersistsTheLatestAcceptedMetadataWithoutDroppingTheWholeSave()
    {
        var fs = new MockFileSystem();
        var path = Path.GetFullPath("oversized-titles.json");
        var cache = new TitleMetadataCache(fileSystem: fs, cachePath: path, clock: _clock);
        cache.Store(_config, Snapshot());
        Assert.True(cache.Save());
        var overview = new string('x', 4096);
        for (var id = 1; id <= 4096; id++) cache.Store(_config, Snapshot() with { TmdbId = id, Overview = overview });
        Assert.True(cache.Save());
        Assert.InRange(fs.FileInfo.New(path).Length, 1, 16 * 1024 * 1024);
        Assert.False(fs.File.Exists(path + ".tmp"));
        Assert.Equal(overview, cache.Get(_config, 4096, "movie")!.Overview);
        Assert.Equal(overview, new TitleMetadataCache(fileSystem: fs, cachePath: path, clock: _clock).Get(_config, 4096, "movie")!.Overview);
    }

    [Fact]
    public void FreshAndExplicitEmptyFieldsRenewOnlyTheirOwnAcquisitionTimes()
    {
        var cache = new TitleMetadataCache(clock: _clock);
        var acquired = _clock.Now;
        cache.Store(_config, Snapshot() with { OriginalLanguage = "ja", Overview = "old" });
        _clock.Now = acquired.AddDays(24);
        cache.Store(_config, new TitleMetadataSnapshot { TmdbId = 123, Keywords = [], Overview = "new", FetchedAtUtc = _clock.Now });
        _clock.Now = acquired.AddDays(31);
        var snapshot = cache.Get(_config, 123, "movie")!;
        Assert.Empty(snapshot.Keywords!.Value);
        Assert.Equal("new", snapshot.Overview);
        Assert.Null(snapshot.OriginalLanguage);
        Assert.Equal(acquired.AddDays(24), snapshot.FieldFetchedAtUtc![nameof(TitleMetadataSnapshot.Keywords)]);
    }

    [Fact]
    public void RefreshReservationProgressesBeyondTheFirstBudgetEvenWithPermanentFailures()
    {
        var cache = new TitleMetadataCache(clock: _clock);
        var titles = Enumerable.Range(1, 300).Select(id => (id, "movie")).ToArray();
        var visited = new HashSet<int>();
        for (var pass = 0; pass < 3; pass++)
        {
            var reserved = cache.ReserveRefreshes(_config, titles, 128);
            Assert.Equal(128, reserved.Length);
            visited.UnionWith(reserved.Select(title => title.TmdbId));
            foreach (var title in reserved) Assert.True(cache.DispatchRefresh(_config, title.TmdbId, title.MediaType, null));
            foreach (var title in reserved.Where(title => title.TmdbId % 2 == 0)) cache.Store(_config, Snapshot() with { TmdbId = title.TmdbId });
            cache.ReleaseRefreshes(_config, reserved, null);
            _clock.Now = _clock.Now.AddDays(8);
        }

        Assert.Equal(300, visited.Count);
    }

    [Fact]
    public void RefreshRotationAlsoReachesTitlesBeyondTheBoundedCacheAndRetryCapacity()
    {
        var cache = new TitleMetadataCache(clock: _clock);
        var titles = Enumerable.Range(1, 4608).Select(id => (id, "movie")).ToArray();
        var visited = new HashSet<int>();
        for (var pass = 0; pass < 36; pass++)
        {
            var reserved = cache.ReserveRefreshes(_config, titles, 128);
            Assert.Equal(128, reserved.Length);
            visited.UnionWith(reserved.Select(title => title.TmdbId));
            foreach (var title in reserved) Assert.True(cache.DispatchRefresh(_config, title.TmdbId, title.MediaType, null));
            cache.ReleaseRefreshes(_config, reserved, null);
            _clock.Now = _clock.Now.AddDays(8);
        }

        Assert.Equal(titles.Length, visited.Count);
        Assert.Empty(cache.ReserveRefreshes(_config, [], 128));
        Assert.Empty(cache.ReserveRefreshes(_config, titles, 0));
    }

    [Fact]
    public void CapturedRequestLanguageCannotBeStoredUnderTheLiveLanguage()
    {
        var serverConfig = new ServerConfiguration { PreferredMetadataLanguage = "de" };
        var manager = new Mock<IServerConfigurationManager>();
        manager.SetupGet(value => value.Configuration).Returns(serverConfig);
        var cache = new TitleMetadataCache(manager.Object, clock: _clock);
        cache.Store(_config, Snapshot(), "en");
        Assert.Null(cache.Get(_config, 123, "movie"));
        Assert.True(cache.TryBeginRefresh(_config, 123, "movie"));
        serverConfig.PreferredMetadataLanguage = "en";
        Assert.NotNull(cache.Get(_config, 123, "movie"));
    }

    [Fact]
    public void UndispatchedReservationsAreReleasedWithoutCooldownWhileDispatchedFailuresKeepTheirCooldown()
    {
        var cache = new TitleMetadataCache(clock: _clock);
        var titles = Enumerable.Range(1, 256).Select(id => (id, "movie")).ToArray();
        var first = cache.ReserveRefreshes(_config, titles, 128, "en");
        Assert.Equal(128, first.Length);
        foreach (var title in first.Take(21)) Assert.True(cache.DispatchRefresh(_config, title.TmdbId, title.MediaType, "en"));
        cache.ReleaseRefreshes(_config, first, "en");
        var next = cache.ReserveRefreshes(_config, titles, 128, "en");
        Assert.All(next, title => Assert.DoesNotContain(title.TmdbId, first.Take(21).Select(started => started.TmdbId)));
        Assert.True(cache.DispatchRefresh(_config, next[0].TmdbId, next[0].MediaType, "en"));
        cache.ReleaseRefreshes(_config, next, "en");
        var remaining = cache.ReserveRefreshes(_config, titles, 128, "en");
        Assert.Contains(remaining, title => title.TmdbId == first[21].TmdbId);
        cache.ReleaseRefreshes(_config, remaining, "en");
    }

    [Fact]
    public void CapturedReservationLanguageControlsTheAttemptRegardlessOfLiveLanguageChanges()
    {
        var serverConfiguration = new ServerConfiguration { PreferredMetadataLanguage = "en" };
        var server = new Mock<IServerConfigurationManager>();
        server.SetupGet(value => value.Configuration).Returns(serverConfiguration);
        var cache = new TitleMetadataCache(server.Object, clock: _clock);
        var reserved = cache.ReserveRefreshes(_config, [(123, "movie")], 1, "en");
        serverConfiguration.PreferredMetadataLanguage = "de";
        Assert.True(cache.DispatchRefresh(_config, 123, "movie", "en"));
        cache.ReleaseRefreshes(_config, reserved, "en");
        Assert.True(cache.TryBeginRefresh(_config, 123, "movie"));
        serverConfiguration.PreferredMetadataLanguage = "en";
        Assert.False(cache.TryBeginRefresh(_config, 123, "movie"));
    }

    [Theory]
    [InlineData("matching", true)]
    [InlineData("different-time", false)]
    [InlineData("different-language", false)]
    [InlineData("undispatched", false)]
    public void LocalDeferralCanReleaseOnlyItsOwnCapturedRefreshAttempt(string boundary, bool released)
    {
        var cache = new TitleMetadataCache(clock: _clock);
        Assert.False(cache.DispatchRefresh(_config, 123, "movie", "en", out var undispatched));
        Assert.Equal(default, undispatched);
        Assert.Single(cache.ReserveRefreshes(_config, [(123, "movie")], 1, "en"));
        Assert.True(cache.DispatchRefresh(_config, 123, "movie", "en", out var startedAt));
        var at = boundary == "different-time" ? startedAt.AddSeconds(1) : startedAt;
        if (boundary == "undispatched") at = default;
        cache.ReleaseDeferredAttempt(_config, 123, "movie", boundary == "different-language" ? "sv" : "en", at);
        Assert.Equal(released, cache.ReserveRefreshes(_config, [(123, "movie")], 1, "en").Length == 1);
    }

    [Fact]
    public void LateLocalDeferralCannotEraseANewerRefreshAttemptsCooldown()
    {
        var cache = new TitleMetadataCache(clock: _clock);
        Assert.Single(cache.ReserveRefreshes(_config, [(123, "movie")], 1, "en"));
        Assert.True(cache.DispatchRefresh(_config, 123, "movie", "en", out var original));
        _clock.Now = _clock.Now.AddMinutes(16);
        Assert.Single(cache.ReserveRefreshes(_config, [(123, "movie")], 1, "en"));
        Assert.True(cache.DispatchRefresh(_config, 123, "movie", "en", out var current));
        cache.ReleaseDeferredAttempt(_config, 123, "movie", "en", original);
        Assert.Empty(cache.ReserveRefreshes(_config, [(123, "movie")], 1, "en"));
        cache.ReleaseDeferredAttempt(_config, 123, "movie", "en", current);
        Assert.Single(cache.ReserveRefreshes(_config, [(123, "movie")], 1, "en"));
    }

    [Fact]
    public void OlderPublicationReturnsOnlyTheFreshFieldsOfTheStoredWinningSnapshot()
    {
        var cache = new TitleMetadataCache(clock: _clock);
        var original = _clock.Now;
        cache.Store(_config, Snapshot());
        _clock.Now = original.AddDays(24);
        cache.Store(_config, new TitleMetadataSnapshot { TmdbId = 123, GenreIds = [16], FetchedAtUtc = _clock.Now });
        _clock.Now = original.AddDays(31);
        var returned = cache.Store(_config, new TitleMetadataSnapshot { TmdbId = 123, FetchedAtUtc = original.AddDays(20) }, null)!;
        Assert.Null(returned.Keywords);
        Assert.Equal(new[] { 16 }, returned.GenreIds!.Value);
        Assert.Equal(original.AddDays(24), returned.FetchedAtUtc);
        Assert.Null(cache.Get(_config, 123, "movie")!.Keywords);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task StalledPersistenceHasABoundedCancelableWaitAndCannotAccumulateWriters(bool cancel)
    {
        var fs = new Mock<IFileSystem>();
        var file = new Mock<IFile>();
        fs.SetupGet(value => value.File).Returns(file.Object);
        fs.SetupGet(value => value.Directory).Returns(new Mock<IDirectory>().Object);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        file.Setup(value => value.WriteAllText(It.IsAny<string>(), It.IsAny<string>())).Callback(() =>
        {
            started.TrySetResult();
            release.Wait(TestContext.Current.CancellationToken);
        });
        var waitClock = new Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures.ControlledWaitTimeProvider();
        var cache = new TitleMetadataCache(fileSystem: fs.Object, cachePath: Path.GetFullPath("cancelable-titles.json"), clock: _clock)
        {
            WaitTimeProvider = cancel ? waitClock : TimeProvider.System
        };
        cache.Store(_config, Snapshot());
        using var cancellation = new CancellationTokenSource();
        var save = cache.SaveAsync(cancellation.Token);
        try
        {
            await started.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            if (cancel)
            {
                cancellation.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => save.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            }
            else
            {
                Assert.False(await save.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            }

            var joining = cache.SaveAsync(TestContext.Current.CancellationToken);
            if (cancel) waitClock.ExpireDeadlines();
            Assert.False(await joining.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken));
            file.Verify(value => value.WriteAllText(It.IsAny<string>(), It.IsAny<string>()), Times.Once);
            file.Verify(value => value.Move(It.IsAny<string>(), It.IsAny<string>(), true), Times.Never);
            Assert.NotNull(cache.Get(_config, 123, "movie"));
        }
        finally
        {
            release.Set();
            Assert.True(await cache.SaveAsync(TestContext.Current.CancellationToken).WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        }
    }

    [Fact]
    public void AbsentOptionalServerConfigurationUsesTheUnlocalizedProviderScope()
    {
        var manager = new Mock<IServerConfigurationManager>();
        manager.SetupGet(value => value.Configuration).Returns((ServerConfiguration)null!);
        var cache = new TitleMetadataCache(manager.Object, clock: _clock);
        cache.Store(_config, Snapshot());
        Assert.NotNull(cache.Get(_config, 123, "movie"));
    }

    [Theory]
    [InlineData(-31)]
    [InlineData(1)]
    public void ImportedFieldTimesCannotMakeExpiredOrFutureEvidenceUsable(int acquiredDay)
    {
        var cache = new TitleMetadataCache(clock: _clock);
        var metadata = Snapshot() with
        {
            GenreIds = [16],
            OriginalLanguage = "ja",
            FieldFetchedAtUtc = ImmutableDictionary<string, DateTime>.Empty.Add(nameof(TitleMetadataSnapshot.Keywords), _clock.Now.AddDays(acquiredDay))
        };
        cache.Store(_config, metadata);
        var snapshot = cache.Get(_config, 123, "movie")!;
        Assert.Null(snapshot.Keywords);
        Assert.Equal("ja", snapshot.OriginalLanguage);
        Assert.Equal(16, Assert.Single(snapshot.GenreIds!.Value));
    }

    [Fact]
    public void ASerializedNullCacheIsTreatedAsAbsentOptionalMetadata()
    {
        var fs = new MockFileSystem();
        var path = Path.GetFullPath("null-titles.json");
        fs.AddFile(path, "null");
        var cache = new TitleMetadataCache(fileSystem: fs, cachePath: path, clock: _clock);
        Assert.Null(cache.Get(_config, 123, "movie"));
        Assert.True(cache.Save());
        Assert.Empty(JsonSerializer.Deserialize<Dictionary<string, TitleMetadataSnapshot>>(fs.File.ReadAllText(path), JsonDefaults.Options)!);
    }

    [Fact]
    public void PersistenceFailureCannotRemoveTheInMemoryFallback()
    {
        var fs = new Mock<IFileSystem>();
        var file = new Mock<IFile>();
        var directory = new Mock<IDirectory>();
        fs.SetupGet(value => value.File).Returns(file.Object);
        fs.SetupGet(value => value.Directory).Returns(directory.Object);
        file.Setup(value => value.WriteAllText(It.IsAny<string>(), It.IsAny<string>())).Throws(new IOException("read-only disk"));
        var cache = new TitleMetadataCache(fileSystem: fs.Object, cachePath: Path.GetFullPath("titles.json"), clock: _clock);
        cache.Store(_config, Snapshot());
        Assert.False(cache.Save());
        Assert.NotNull(cache.Get(_config, 123, "movie"));
    }

    [Fact]
    public async Task SlowPersistenceDoesNotHoldTheReadLockOrBlockRequests()
    {
        var fs = new Mock<IFileSystem>();
        var file = new Mock<IFile>();
        fs.SetupGet(value => value.File).Returns(file.Object);
        fs.SetupGet(value => value.Directory).Returns(new Mock<IDirectory>().Object);
        var writing = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        file.Setup(value => value.WriteAllText(It.IsAny<string>(), It.IsAny<string>())).Callback(() =>
        {
            writing.TrySetResult();
            release.Wait(TestContext.Current.CancellationToken);
        });
        var cache = new TitleMetadataCache(fileSystem: fs.Object, cachePath: Path.GetFullPath("titles.json"), clock: _clock);
        cache.Store(_config, Snapshot());
        var save = Task.Factory.StartNew(cache.Save, TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
        try
        {
            await writing.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            var read = Task.Factory.StartNew(() => cache.Get(_config, 123, "movie"), TestContext.Current.CancellationToken, TaskCreationOptions.LongRunning, TaskScheduler.Default);
            Assert.NotNull(await read.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
        }
        finally
        {
            release.Set();
            await save.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
        }
    }

    private TitleMetadataSnapshot Snapshot() => new() { TmdbId = 123, Keywords = ["anime"], FetchedAtUtc = _clock.Now };

    private static TitleMetadataSnapshot CompleteScoringSnapshot(DateTime acquiredAtUtc)
        => TitleMetadataSnapshot.FromDetail(new Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery.SeerrMediaDetailResponse
        {
            Id = 123,
            Genres = [new() { Id = 16, Name = "Animation" }],
            Keywords = [new() { Id = 1, Name = "anime" }],
            ProductionCompanies = [],
            Credits = new Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery.SeerrCredits { Cast = [], Crew = [] }
        }, "movie", acquiredAtUtc);

    [Fact]
    public void ReplacingAnEntryRemovesOnlyItsAliasesAndPreservesOtherEntriesClaimingTheSameAlias()
    {
        var fs = new MockFileSystem();
        var path = Path.GetFullPath("reverse-aliases.json");
        var cache = new TitleMetadataCache(fileSystem: fs, cachePath: path, clock: _clock);
        cache.Store(_config, Snapshot() with { MediaType = "tv", TvdbId = 456, ImdbId = "tt123456", Overview = "first" });
        cache.Store(_config, Snapshot() with { TmdbId = 999, MediaType = "tv", TvdbId = 456, ImdbId = "tt123456", Overview = "second" });
        Assert.True(cache.Save());
        // The reverse index must also be complete after loading an existing file.
        cache = new TitleMetadataCache(fileSystem: fs, cachePath: path, clock: _clock);
        Assert.Null(cache.Get(_config, 0, "tv", 456));
        Assert.Null(cache.Get(_config, 0, "tv", imdbId: "tt123456"));
        _clock.Now = _clock.Now.AddMinutes(1);
        cache.Store(_config, Snapshot() with { MediaType = "tv", TvdbId = 789, ImdbId = "tt654321", Overview = "corrected" });
        Assert.Equal(999, cache.Get(_config, 0, "tv", 456)!.TmdbId);
        Assert.Equal(999, cache.Get(_config, 0, "tv", imdbId: "tt123456")!.TmdbId);
        Assert.Equal(123, cache.Get(_config, 0, "tv", 789)!.TmdbId);
        Assert.Equal("corrected", cache.Get(_config, 0, "tv", imdbId: "tt654321")!.Overview);
        Assert.True(cache.Save());
        Assert.Equal(999, new TitleMetadataCache(fileSystem: fs, cachePath: path, clock: _clock).Get(_config, 0, "tv", 456)!.TmdbId);
    }

    [Fact]
    public void ExpiredOversizedMetadataDoesNotPreventSavingOneRefreshedTitle()
    {
        var fs = new MockFileSystem();
        var path = Path.GetFullPath("expired-oversized-titles.json");
        var cache = new TitleMetadataCache(fileSystem: fs, cachePath: path, clock: _clock);
        var acquired = _clock.Now;
        var overview = new string('x', 4096);
        for (var id = 1; id <= 4096; id++) cache.Store(_config, Snapshot() with { TmdbId = id, Overview = overview });
        Assert.True(cache.Save());
        _clock.Now = acquired.AddDays(31);
        cache.Store(_config, Snapshot() with { TmdbId = 4096, Overview = "fresh" });
        Assert.True(cache.Save());
        var stored = Assert.Single(JsonSerializer.Deserialize<Dictionary<string, TitleMetadataSnapshot>>(fs.File.ReadAllText(path), JsonDefaults.Options)!);
        Assert.Equal(4096, stored.Value.TmdbId);
        Assert.Equal("fresh", stored.Value.Overview);
        Assert.Equal(_clock.Now, stored.Value.FetchedAtUtc);
        var restored = new TitleMetadataCache(fileSystem: fs, cachePath: path, clock: _clock);
        Assert.Null(restored.Get(_config, 1, "movie"));
        Assert.Equal("fresh", restored.Get(_config, 4096, "movie")!.Overview);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void SourceReconciliationPreservesOrRenewsTheSelectedTvdbFieldsAcquisition(bool renewed, bool newerImdbObservation)
    {
        _config.SonarrInstances = [new ArrInstanceConfig { Url = "https://sonarr.example.test", ApiKey = "test-sonarr" }];
        var source = new MetadataSourceScope("sonarr", "https://sonarr.example.test", "test-sonarr");
        var cache = new TitleMetadataCache(clock: _clock);
        var acquired = _clock.Now;
        cache.StoreSupplemental(_config, new TitleMetadataSnapshot { TmdbId = 123, TvdbId = 456, MediaType = "tv", FetchedAtUtc = acquired }, source, null);
        _clock.Now = acquired.AddDays(20);
        cache.StoreSupplemental(_config, new TitleMetadataSnapshot { TmdbId = 123, TvdbId = renewed ? 456 : 0, MediaType = "tv", Overview = "partial", FetchedAtUtc = _clock.Now }, source, null);
        if (newerImdbObservation) _clock.Now = _clock.Now.AddDays(1);
        cache.StoreSupplemental(_config, new TitleMetadataSnapshot { ImdbId = "tt123456", MediaType = "tv", FetchedAtUtc = _clock.Now }, source, null);
        var result = cache.Get(_config, 123, "tv", imdbId: "tt123456")!;
        Assert.Equal(456, result.TvdbId);
        Assert.Equal(renewed ? acquired.AddDays(20) : acquired, result.FieldFetchedAtUtc![nameof(TitleMetadataSnapshot.TvdbId)]);
        _clock.Now = acquired.AddDays(31);
        Assert.Equal(renewed ? 456 : 0, cache.Get(_config, 123, "tv", imdbId: "tt123456")!.TvdbId);
    }

    [Fact]
    public void CreditAcquisitionTimesBoundTheExclusionValidityStamp()
    {
        var cache = new TitleMetadataCache(clock: _clock);
        cache.Store(_config, new TitleMetadataSnapshot
        {
            TmdbId = 77, MediaType = "movie", FetchedAtUtc = _clock.Now,
            Credits = new CreditMetadataSnapshot { TmdbId = 77, MediaType = "movie", Cast = new CreditField { People = [], Complete = true, AcquiredAtUtc = _clock.Now.AddDays(1) } }
        });
        var stamp = cache.CaptureExclusionStamp();
        Assert.True(cache.IsExclusionStampCurrent(stamp));
        _clock.Now = _clock.Now.AddYears(2);
        Assert.False(cache.IsExclusionStampCurrent(stamp));
    }

    private sealed class Clock : TimeProvider
    {
        internal DateTime Now { get; set; } = new(2026, 11, 19, 12, 0, 0, DateTimeKind.Utc);

        public override DateTimeOffset GetUtcNow() => new(Now);
    }
}
