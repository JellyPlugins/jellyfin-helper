using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.Training;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Recommendation.Engine.Training;

/// <summary>
///     Tests for TrainingFeatureComputer, the shared training-time feature helpers that must remain in lock-step with the live scoring path.
/// </summary>
public class TrainingFeatureComputerTests
{
    // Shared single-genre array reused across watched-item fixtures to avoid re-allocating a constant
    // array on every loop iteration (Sonar S3887: prefer static readonly over repeated constant args).
    private static readonly string[] DramaGenre = ["Drama"];

    // Shared billing-map fixture arrays (same S3887 rationale; BuildBillingMapFromCache never mutates its inputs).
    private static readonly string[] BillingNamesWithBlanks = ["Alice", "", "  ", "Bob"];
    private static readonly double[] BillingOrders = [3.0, 9.0, 9.0, 1.0];

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NumericProducersExposeObservedLocalPopularityToPolicyOneIncludingZero(bool recommendation)
    {
        var features = new CandidateFeatures { CollaborativeScore = 0 };
        var clock = DateTime.UtcNow;
        if (recommendation)
        {
            TrainingFeatureComputer.ApplyRecommendationNumericMetadata(features, new() { CommunityRating = 0, CriticRating = 0 }, clock, 2000);
        }
        else
        {
            TrainingFeatureComputer.ApplyNumericMetadata(features, new() { AcquiredAtUtc = clock, CommunityRating = 0, CriticRating = 0 }, clock, 2000);
        }

        Assert.True(features.HasPopularityMetadata);
        var vector = new double[CandidateFeatures.FeatureCount];
        var means = Enumerable.Repeat(.73, CandidateFeatures.FeatureCount).ToArray();
        features.WriteForModel(vector, means, 1);
        Assert.Equal(features.PopularityScore, vector[(int)FeatureIndex.PopularityScore]);
        features.IsExternalCandidate = true;
        features.WriteForModel(vector, means, 1);
        Assert.Equal(.73, vector[(int)FeatureIndex.PopularityScore]);
        var external = new CandidateFeatures { IsExternalCandidate = true };
        if (recommendation)
        {
            TrainingFeatureComputer.ApplyRecommendationNumericMetadata(external, new() { CommunityRating = 0, CriticRating = 0 }, clock, 2000);
        }
        else
        {
            TrainingFeatureComputer.ApplyNumericMetadata(external, new() { AcquiredAtUtc = clock, CommunityRating = 0, CriticRating = 0 }, clock, 2000);
        }

        external.WriteForModel(vector, means, 0);
        Assert.Equal(external.PopularityScore, vector[(int)FeatureIndex.PopularityScore]);
        external.WriteForModel(vector, means, 1);
        Assert.Equal(.73, vector[(int)FeatureIndex.PopularityScore]);
    }

    // BuildStudioPreferenceSetFromCache

    [Fact]
    public void BuildBillingMapFromCache_BlankNames_Skipped()
    {
        // Blank cast entries carry no signal: they are dropped instead of creating
        // empty-string keys that would poison people matching downstream.
        var map = TrainingFeatureComputer.BuildBillingMapFromCache(
            BillingNamesWithBlanks,
            BillingOrders);

        Assert.Equal(2, map.Count);
        Assert.Equal(3.0, map["Alice"]);
        Assert.Equal(1.0, map["Bob"]);
    }

    [Fact]
    public void BuildStudioPreferenceSetFromCache_EmptyProfile_ReturnsEmpty()
    {
        var profile = new UserWatchProfile();
        var lookup = new Dictionary<Guid, IReadOnlyList<string>>();

        var result = TrainingFeatureComputer.BuildStudioPreferenceSetFromCache(profile, lookup);

        Assert.Empty(result);
    }

    [Fact]
    public void BuildStudioPreferenceSetFromCache_SkipsItemsWithoutMeaningfulInteraction()
    {
        var profile = new UserWatchProfile();
        var itemId = Guid.NewGuid();
        // Interaction-less item: not Played, not favorite, PlayCount==0, PlaybackPositionTicks==0.
        profile.WatchedItems.Add(new WatchedItemInfo { ItemId = itemId });

        var lookup = new Dictionary<Guid, IReadOnlyList<string>>
        {
            [itemId] = new[] { "Studio A" }
        };

        Assert.Empty(TrainingFeatureComputer.BuildStudioPreferenceSetFromCache(profile, lookup));
    }

    [Fact]
    public void BuildStudioPreferenceSetFromCache_MergesItemAndSeriesStudios()
    {
        var itemId = Guid.NewGuid();
        var seriesId = Guid.NewGuid();
        var profile = new UserWatchProfile();
        profile.WatchedItems.Add(new WatchedItemInfo
        {
            ItemId = itemId,
            Played = true,
            SeriesId = seriesId
        });

        var lookup = new Dictionary<Guid, IReadOnlyList<string>>
        {
            [itemId] = new[] { "ItemStudio" },
            [seriesId] = new[] { "SeriesStudio" }
        };

        var result = TrainingFeatureComputer.BuildStudioPreferenceSetFromCache(profile, lookup,
            new Dictionary<Guid, TitleMetadataSnapshot?> { [seriesId] = Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures.TestMockFactory.CreateProducerMetadata(2, "SeriesStudio", "tv") });

        Assert.DoesNotContain("ItemStudio", result);
        Assert.Contains("producer:tmdb:production-company:2", result);
    }

    [Fact]
    public void BuildStudioPreferenceSetFromCache_IgnoresWhitespaceAndNullEntries()
    {
        var itemId = Guid.NewGuid();
        var profile = new UserWatchProfile();
        profile.WatchedItems.Add(new WatchedItemInfo { ItemId = itemId, Played = true });

        var lookup = new Dictionary<Guid, IReadOnlyList<string>>
        {
            [itemId] = new[] { "  ", "", "Real Studio", "\t" }
        };

        var result = TrainingFeatureComputer.BuildStudioPreferenceSetFromCache(profile, lookup,
            new Dictionary<Guid, TitleMetadataSnapshot?> { [itemId] = Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures.TestMockFactory.CreateProducerMetadata(1, "Real Studio") });

        Assert.Single(result);
        Assert.Contains("producer:tmdb:production-company:1", result);
    }

    [Fact]
    public void BuildStudioPreferenceSetFromCache_IsCaseInsensitive()
    {
        // HashSet must dedupe "Studio A" and "STUDIO A" to a single entry.
        var i1 = Guid.NewGuid();
        var i2 = Guid.NewGuid();
        var profile = new UserWatchProfile();
        profile.WatchedItems.Add(new WatchedItemInfo { ItemId = i1, Played = true });
        profile.WatchedItems.Add(new WatchedItemInfo { ItemId = i2, Played = true });

        var lookup = new Dictionary<Guid, IReadOnlyList<string>>
        {
            [i1] = new[] { "Studio A" },
            [i2] = new[] { "STUDIO A", "studio a" }
        };

        var result = TrainingFeatureComputer.BuildStudioPreferenceSetFromCache(profile, lookup,
            new Dictionary<Guid, TitleMetadataSnapshot?> { [i1] = Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures.TestMockFactory.CreateProducerMetadata(1, "Studio A"), [i2] = Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures.TestMockFactory.CreateProducerMetadata(1, "STUDIO A") });

        Assert.Single(result);
    }

    [Fact]
    public void BuildStudioPreferenceSetFromCache_SkipsMissingItemWithSeriesLookupOnly()
    {
        // An episode may not be in the item lookup, only its series is.
        var itemId = Guid.NewGuid();
        var seriesId = Guid.NewGuid();
        var profile = new UserWatchProfile();
        profile.WatchedItems.Add(new WatchedItemInfo
        {
            ItemId = itemId,
            Played = true,
            SeriesId = seriesId
        });

        var lookup = new Dictionary<Guid, IReadOnlyList<string>>
        {
            [seriesId] = new[] { "SeriesOnly" }
        };

        var result = TrainingFeatureComputer.BuildStudioPreferenceSetFromCache(profile, lookup,
            new Dictionary<Guid, TitleMetadataSnapshot?> { [seriesId] = Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures.TestMockFactory.CreateProducerMetadata(2, "SeriesOnly", "tv") });

        Assert.Single(result);
        Assert.Contains("producer:tmdb:production-company:2", result);
    }

    [Fact]
    public void BuildStudioPreferenceSetFromCache_NullSeriesId_UsesOnlyItemLookup()
    {
        var itemId = Guid.NewGuid();
        var profile = new UserWatchProfile();
        profile.WatchedItems.Add(new WatchedItemInfo { ItemId = itemId, Played = true, SeriesId = null });
        var lookup = new Dictionary<Guid, IReadOnlyList<string>>
        {
            [itemId] = new[] { "ItemStudio" }
        };

        var result = TrainingFeatureComputer.BuildStudioPreferenceSetFromCache(profile, lookup,
            new Dictionary<Guid, TitleMetadataSnapshot?> { [itemId] = Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures.TestMockFactory.CreateProducerMetadata(1, "ItemStudio") });

        Assert.Single(result);
        Assert.Contains("producer:tmdb:production-company:1", result);
    }

    // BuildTagPreferenceSetFromCache

    [Fact]
    public void BuildTagPreferenceSetFromCache_SkipsItemsWithoutMeaningfulInteraction()
    {
        var itemId = Guid.NewGuid();
        var profile = new UserWatchProfile();
        profile.WatchedItems.Add(new WatchedItemInfo { ItemId = itemId });

        var lookup = new Dictionary<Guid, IReadOnlyList<string>>
        {
            [itemId] = new[] { "TagA" }
        };

        Assert.Empty(TrainingFeatureComputer.BuildTagPreferenceSetFromCache(profile, lookup));
    }

    [Fact]
    public void BuildTagPreferenceSetFromCache_MergesItemAndSeriesTags_CaseInsensitive()
    {
        var itemId = Guid.NewGuid();
        var seriesId = Guid.NewGuid();
        var profile = new UserWatchProfile();
        profile.WatchedItems.Add(new WatchedItemInfo
        {
            ItemId = itemId,
            IsFavorite = true, // still meaningful interaction
            SeriesId = seriesId
        });

        var lookup = new Dictionary<Guid, IReadOnlyList<string>>
        {
            [itemId] = new[] { "Cyberpunk", "  ", "" },
            [seriesId] = new[] { "CYBERPUNK", "Dystopia" }
        };

        var result = TrainingFeatureComputer.BuildTagPreferenceSetFromCache(profile, lookup);

        Assert.Equal(2, result.Count);
        // Exact stored form: first-insert wins for dedup, tags kept in original casing. "Cyberpunk" (from itemId) wins over "CYBERPUNK" (from seriesId).
        Assert.True(result.Contains("Cyberpunk", StringComparer.Ordinal), "Expected exact casing 'Cyberpunk'");
        Assert.True(result.Contains("Dystopia", StringComparer.Ordinal), "Expected exact casing 'Dystopia'");
    }

    // ComputeTagSimilarityFromCache

    public static TheoryData<string[], string[], double> TagSimilarityFromCacheCases() => new()
    {
        { [], ["A"], 0.0 },
        { ["A"], [], 0.0 },
        { ["A", "B"], ["A", "B"], 1.0 },
        { ["action", "DRAMA"], ["Action", "drama"], 1.0 },
        { ["Action", "action"], ["ACTION"], 1.0 },
        { ["A", "B"], ["A", "C"], 1.0 / 3.0 },
    };

    [Theory]
    [MemberData(nameof(TagSimilarityFromCacheCases))]
    public void ComputeTagSimilarityFromCache_Value(string[] candidate, string[] preferred, double expected)
    {
        var preferredSet = new HashSet<string>(preferred, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(expected, TrainingFeatureComputer.ComputeTagSimilarityFromCache(candidate, preferredSet), precision: 5);
    }

    // ComputeContentNearestNeighborFromCache

    [Fact]
    public void ComputeContentNearestNeighborFromCache_EmptyWatchedGenres_ReturnsZero()
    {
        // Contract: all three parallel lists must have identical length.
        var result = TrainingFeatureComputer.ComputeContentNearestNeighborFromCache(
            new[] { "Action" },
            Array.Empty<string>(),
            Array.Empty<string>(),
            watchedGenreSets: new List<HashSet<string>>(),
            watchedPeopleSets: new List<HashSet<string>>(),
            watchedStudioSets: new List<HashSet<string>>());

        Assert.Equal(0.0, result);
    }

    [Fact]
    public void ComputeContentNearestNeighborFromCache_EmptyCandidateGenres_ReturnsZero()
    {
        // Parallel-array invariant: watchedPeople/Studios must match watchedGenres length,
        // even when we only care about the genre-empty guard.
        var watchedGenres = new List<HashSet<string>>
        {
            new(StringComparer.OrdinalIgnoreCase) { "Action" }
        };
        var watchedPeople = new List<HashSet<string>> { new(StringComparer.OrdinalIgnoreCase) };
        var watchedStudios = new List<HashSet<string>> { new(StringComparer.OrdinalIgnoreCase) };

        var result = TrainingFeatureComputer.ComputeContentNearestNeighborFromCache(
            Array.Empty<string>(),
            Array.Empty<string>(),
            Array.Empty<string>(),
            watchedGenres,
            watchedPeople,
            watchedStudios);

        Assert.Equal(0.0, result);
    }

    [Fact]
    public void ComputeContentNearestNeighborFromCache_PropagatesToContentScoring_NonZeroForOverlap()
    {
        // The exact score is delegated to ContentScoring, but with an exact genre overlap the return value must be in the valid [0, 1] range and non-zero (positive signal).
        var watchedGenres = new List<HashSet<string>>
        {
            new(StringComparer.OrdinalIgnoreCase) { "Action", "Thriller" }
        };
        var watchedPeople = new List<HashSet<string>> { new(StringComparer.OrdinalIgnoreCase) };
        var watchedStudios = new List<HashSet<string>> { new(StringComparer.OrdinalIgnoreCase) };

        var result = TrainingFeatureComputer.ComputeContentNearestNeighborFromCache(
            new[] { "Action", "Thriller" },
            Array.Empty<string>(),
            Array.Empty<string>(),
            watchedGenres,
            watchedPeople,
            watchedStudios);

        Assert.Equal(0.5, result, precision: 10);
    }

    [Fact]
    public void ComputeContentNearestNeighborFromCache_ParallelArrayInvariantHonored()
    {
        // Locks in the contract that all three parallel-array lists must be the same length.
        var watchedGenres = new List<HashSet<string>>
        {
            new(StringComparer.OrdinalIgnoreCase) { "Action" },
            new(StringComparer.OrdinalIgnoreCase) { "Drama" }
        };
        var watchedPeople = new List<HashSet<string>>
        {
            new(StringComparer.OrdinalIgnoreCase) { "Alice" },
            new(StringComparer.OrdinalIgnoreCase) { "Bob" }
        };
        var watchedStudios = new List<HashSet<string>>
        {
            new(StringComparer.OrdinalIgnoreCase) { "StudioA" },
            new(StringComparer.OrdinalIgnoreCase) { "StudioB" }
        };

        var result = TrainingFeatureComputer.ComputeContentNearestNeighborFromCache(
            candidateGenres: new[] { "Action" },
            candidatePeople: new[] { "Alice" },
            candidateStudios: new[] { "StudioA" },
            watchedGenres,
            watchedPeople,
            watchedStudios);

        // Full overlap on all three dimensions of the first watched item:
        // genreJaccard=1.0, peopleJaccard=1.0, studioJaccard=1.0 -> composite = 0.50+0.30+0.20 = 1.0
        Assert.Equal(1.0, result, precision: 10);
    }

    // ComputeBestLanguageAffinity

    public static TheoryData<string[], string?, string[], string[], string[], double> BestLanguageAffinityCases() => new()
    {
        { [], null, [], [], [], 0.5 },
        { ["en"], "en", [], [], [], 1.0 },
        { ["EN"], "en", [], [], [], 1.0 },
        { ["de"], "en", ["de"], [], [], 0.85 },
        { ["fr"], "en", [], ["fr"], [], 0.5 },
        { ["it"], "en", [], [], ["it"], 0.3 },
        { ["zh"], "en", [], [], ["it"], 0.1 },
    };

    [Theory]
    [MemberData(nameof(BestLanguageAffinityCases))]
    public void ComputeBestLanguageAffinity_Tier(string[] candidate, string? primaryLang, string[] preferred, string[] tolerated, string[] profileKeys, double expected)
    {
        Assert.NotNull(profileKeys);
        Assert.NotNull(preferred);
        var preferredLangs = new HashSet<string>(preferred, StringComparer.OrdinalIgnoreCase);
        var toleratedLangs = new HashSet<string>(tolerated, StringComparer.OrdinalIgnoreCase);
        var profile = new Dictionary<string, LanguageProfileEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (var key in profileKeys)
        {
            profile[key] = new LanguageProfileEntry();
        }

        // Primary/preferred tiers need real active-choice evidence. Descriptive
        // primary usage alone no longer grants a positive preference tier.
        foreach (var key in preferred)
        {
            profile[key] = new LanguageProfileEntry { ChosenCount = 1 };
        }
        if (primaryLang is not null) profile[primaryLang] = new LanguageProfileEntry { ChosenCount = 2 };

        var result = TrainingFeatureComputer.ComputeBestLanguageAffinity(candidate, primaryLang, preferredLangs, toleratedLangs, profile);
        Assert.Equal(expected, result);
    }

    [Fact]
    public void ComputeBestLanguageAffinity_PrimaryTrumpsEarlierPreferred()
    {
        // Reveals: the "best of" reduction must not stop at the first hit; primary=1.0
        // must trump earlier preferred=0.85 entries even when the primary comes later.
        var preferred = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "de" };
        var result = TrainingFeatureComputer.ComputeBestLanguageAffinity(
            new[] { "de", "en" }, // preferred first, primary second
            primaryLang: "en",
            preferred,
            toleratedLangs: new HashSet<string>(),
            languageProfile: new Dictionary<string, LanguageProfileEntry> { ["en"] = new() { ChosenCount = 2 }, ["de"] = new() { ChosenCount = 1 } });
        Assert.Equal(1.0, result);
    }

    [Fact]
    public void ComputeBestLanguageAffinity_EarlyExitOnPrimary_DoesNotEvaluateExtraCandidates()
    {
        // Behavioural bug guard: once primary=1.0 has been hit, the loop must break. We can't observe short-circuiting directly, but we can prove the return value is 1.0 even when the following candidate would deliver a lower score (0.85).
        var preferred = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "de" };
        var result = TrainingFeatureComputer.ComputeBestLanguageAffinity(
            new[] { "en", "de" },
            primaryLang: "en",
            preferred,
            toleratedLangs: new HashSet<string>(),
            languageProfile: new Dictionary<string, LanguageProfileEntry> { ["en"] = new() { ChosenCount = 2 }, ["de"] = new() { ChosenCount = 1 } });
        Assert.Equal(1.0, result);
    }

    // ComputeLanguageAffinityFromCache / ComputeSubtitleLanguageAffinityFromCache

    [Fact]
    public void ComputeLanguageAffinityFromCache_EmptyCandidateOrProfile_ReturnsNeutral()
    {
        var profile = new UserWatchProfile
        {
            LanguageProfile = new Dictionary<string, LanguageProfileEntry>(StringComparer.OrdinalIgnoreCase)
            {
                ["en"] = new LanguageProfileEntry { ChosenCount = 3 }
            }
        };

        Assert.Equal(0.5, TrainingFeatureComputer.ComputeLanguageAffinityFromCache(Array.Empty<string>(), profile));
        Assert.Equal(0.5, TrainingFeatureComputer.ComputeLanguageAffinityFromCache(new[] { "en" }, new UserWatchProfile()));
    }

    [Fact]
    public void ComputeLanguageAffinityFromCache_MatchesPrimaryLanguage()
    {
        var profile = new UserWatchProfile
        {
            LanguageProfile = new Dictionary<string, LanguageProfileEntry>(StringComparer.OrdinalIgnoreCase)
            {
                ["en"] = new LanguageProfileEntry { ChosenCount = 5 }, // primary
                ["de"] = new LanguageProfileEntry { ChosenCount = 2 }
            }
        };

        Assert.Equal(1.0, TrainingFeatureComputer.ComputeLanguageAffinityFromCache(new[] { "en" }, profile));
    }

    [Fact]
    public void ComputeSubtitleLanguageAffinityFromCache_EmptyCandidateOrProfile_ReturnsNeutral()
    {
        var profile = new UserWatchProfile
        {
            SubtitleLanguageProfile = new Dictionary<string, LanguageProfileEntry>(StringComparer.OrdinalIgnoreCase)
            {
                ["en"] = new LanguageProfileEntry { ChosenCount = 3 }
            }
        };

        Assert.Equal(0.5, TrainingFeatureComputer.ComputeSubtitleLanguageAffinityFromCache(Array.Empty<string>(), profile));
        Assert.Equal(0.5, TrainingFeatureComputer.ComputeSubtitleLanguageAffinityFromCache(new[] { "en" }, new UserWatchProfile()));
    }

    [Fact]
    public void ComputeSubtitleLanguageAffinityFromCache_MatchesPrimarySubtitleLanguage()
    {
        var profile = new UserWatchProfile
        {
            SubtitleLanguageProfile = new Dictionary<string, LanguageProfileEntry>(StringComparer.OrdinalIgnoreCase)
            {
                ["ja"] = new LanguageProfileEntry { ChosenCount = 8 } // primary
            }
        };

        Assert.Equal(1.0, TrainingFeatureComputer.ComputeSubtitleLanguageAffinityFromCache(new[] { "ja" }, profile));
    }

    // ComputeTrainingTemporalAffinity

    [Fact]
    public void ComputeTrainingTemporalAffinity_NullWatchedItem_ReturnsNeutral()
    {
        var profile = new UserWatchProfile();
        var result = TrainingFeatureComputer.ComputeTrainingTemporalAffinity(
            watchedItem: null,
            candidateGenres: new[] { "Action" },
            userProfile: profile,
            isDay: true);
        Assert.Equal(0.5, result);
    }

    [Fact]
    public void ComputeTrainingTemporalAffinity_WatchedWithoutLastPlayedDate_ReturnsNeutral()
    {
        var profile = new UserWatchProfile();
        var target = new WatchedItemInfo { ItemId = Guid.NewGuid(), Played = true, LastPlayedDate = null };
        var result = TrainingFeatureComputer.ComputeTrainingTemporalAffinity(
            target, new[] { "Action" }, profile, isDay: true);
        Assert.Equal(0.5, result);
    }

    [Fact]
    public void ComputeTrainingTemporalAffinity_NullOrEmptyCandidateGenres_ReturnsNeutral()
    {
        var profile = new UserWatchProfile();
        var target = new WatchedItemInfo
        {
            ItemId = Guid.NewGuid(),
            Played = true,
            LastPlayedDate = new DateTime(2026, 1, 3, 12, 0, 0, DateTimeKind.Utc)
        };
        Assert.Equal(0.5, TrainingFeatureComputer.ComputeTrainingTemporalAffinity(target, (IReadOnlyList<string>?)null, profile, true));
        Assert.Equal(0.5, TrainingFeatureComputer.ComputeTrainingTemporalAffinity(target, Array.Empty<string>(), profile, true));
    }

    [Fact]
    public void ComputeTrainingTemporalAffinity_LessThan3InBucket_ReturnsNeutral()
    {
        // Only the target item itself is in the profile -> filtered by the label-leakage guard.
        // Two additional items on the same day -> totalInBucket = 2 < 3 -> neutral.
        var saturday = new DateTime(2026, 1, 3, 12, 0, 0, DateTimeKind.Utc);
        var profile = new UserWatchProfile();
        var targetId = Guid.NewGuid();
        var target = new WatchedItemInfo
        {
            ItemId = targetId,
            Played = true,
            LastPlayedDate = saturday,
            Genres = new[] { "Action" }
        };
        profile.WatchedItems.Add(target);
        profile.WatchedItems.Add(new WatchedItemInfo
        {
            ItemId = Guid.NewGuid(),
            Played = true,
            LastPlayedDate = saturday.AddMinutes(30),
            Genres = new[] { "Action" }
        });
        profile.WatchedItems.Add(new WatchedItemInfo
        {
            ItemId = Guid.NewGuid(),
            Played = true,
            LastPlayedDate = saturday.AddMinutes(60),
            Genres = new[] { "Action" }
        });

        var result = TrainingFeatureComputer.ComputeTrainingTemporalAffinity(
            target, new[] { "Action" }, profile, isDay: true);

        Assert.Equal(0.5, result);
    }

    [Fact]
    public void ComputeTrainingTemporalAffinity_ExcludesTargetItemFromSignal_LabelLeakageGuard()
    {
        // Critical regression guard: the target item itself must NEVER count toward the bucket.
        // If the guard is removed, `totalInBucket` would inflate by 1 and skew training rows.
        var saturday = new DateTime(2026, 1, 3, 12, 0, 0, DateTimeKind.Utc);
        var profile = new UserWatchProfile();
        var targetId = Guid.NewGuid();
        var target = new WatchedItemInfo
        {
            ItemId = targetId,
            Played = true,
            LastPlayedDate = saturday,
            Genres = new[] { "Action" }
        };
        profile.WatchedItems.Add(target); // target present in profile
        // Ten history rows are required independently of the three-match bucket floor.
        for (var i = 0; i < 6; i++) profile.WatchedItems.Add(new WatchedItemInfo { ItemId = Guid.NewGuid(), Played = true, LastPlayedDate = saturday.AddDays(-2), Genres = ["Drama"] });

        // 3 other Action items on same day -> target itself is filtered out, we still get 3 hits.
        for (int i = 0; i < 3; i++)
        {
            profile.WatchedItems.Add(new WatchedItemInfo
            {
                ItemId = Guid.NewGuid(),
                Played = true,
                LastPlayedDate = saturday.AddDays(-7).AddMinutes(i + 1),
                Genres = new[] { "Action" }
            });
        }

        var result = TrainingFeatureComputer.ComputeTrainingTemporalAffinity(
            target, new[] { "Action" }, profile, isDay: true);

        Assert.Equal(1.0, result); // 3 same-day matches, all Action.
    }

    [Fact]
    public void ComputeTrainingTemporalAffinity_ExcludesItemsWithoutPlaybackActivity()
    {
        // Favorite-only items in the profile must NOT count toward totalInBucket.
        var saturday = new DateTime(2026, 1, 3, 12, 0, 0, DateTimeKind.Utc);
        var profile = new UserWatchProfile();
        var target = new WatchedItemInfo
        {
            ItemId = Guid.NewGuid(),
            Played = true,
            LastPlayedDate = saturday,
            Genres = new[] { "Action" }
        };

        // 3 real playback items on Saturday, all Action.
        for (var i = 0; i < 2; i++) profile.WatchedItems.Add(new WatchedItemInfo { ItemId = Guid.NewGuid(), Played = true, LastPlayedDate = saturday.AddDays(-2), Genres = ["Drama"] });
        for (int i = 0; i < 3; i++)
        {
            profile.WatchedItems.Add(new WatchedItemInfo
            {
                ItemId = Guid.NewGuid(),
                Played = true,
                LastPlayedDate = saturday.AddDays(-7).AddMinutes(i + 1),
                Genres = new[] { "Action" }
            });
        }

        // 5 favorite-only items with a mismatching genre - must be excluded (Played=false, PlayCount=0).
        for (int i = 0; i < 5; i++)
        {
            profile.WatchedItems.Add(new WatchedItemInfo
            {
                ItemId = Guid.NewGuid(),
                IsFavorite = true,
                LastPlayedDate = saturday.AddDays(-7).AddMinutes(i + 4),
                Genres = new[] { "Horror" }
            });
        }

        var result = TrainingFeatureComputer.ComputeTrainingTemporalAffinity(
            target, new[] { "Action" }, profile, isDay: true);

        // Only the 3 real playback items count. All match Action -> 3/3 = 1.0.
        Assert.Equal(1.0, result);
    }

    [Fact]
    public void ComputeTrainingTemporalAffinity_HourBucket_RespectsTemporalFeaturesGetTimeBucket()
    {
        // When isDay=false, only items in the SAME hour bucket (afternoon 12-17 for hour=12) count. Items in a different bucket (evening 18+) must be excluded, proving the bucketing logic agrees with TemporalFeatures.GetTimeBucket.
        var saturday12h = new DateTime(2026, 1, 3, 12, 0, 0, DateTimeKind.Utc);
        var saturday20h = new DateTime(2026, 1, 3, 20, 0, 0, DateTimeKind.Utc);
        var profile = new UserWatchProfile();
        var target = new WatchedItemInfo
        {
            ItemId = Guid.NewGuid(),
            Played = true,
            LastPlayedDate = saturday12h,
            Genres = new[] { "Action" }
        };

        // 3 afternoon items, all Action.
        for (int i = 0; i < 3; i++)
        {
            profile.WatchedItems.Add(new WatchedItemInfo
            {
                ItemId = Guid.NewGuid(),
                Played = true,
                LastPlayedDate = saturday12h.AddDays(-7).AddMinutes(i + 1),
                Genres = new[] { "Action" }
            });
        }

        // 10 evening items, all Horror. Must NOT be counted for a noon target.
        for (int i = 0; i < 10; i++)
        {
            profile.WatchedItems.Add(new WatchedItemInfo
            {
                ItemId = Guid.NewGuid(),
                Played = true,
                LastPlayedDate = saturday20h.AddDays(-7).AddMinutes(i),
                Genres = new[] { "Horror" }
            });
        }

        var result = TrainingFeatureComputer.ComputeTrainingTemporalAffinity(
            target, new[] { "Action" }, profile, isDay: false);

        Assert.Equal(1.0, result);
    }

    // Business meaning: an episode-heavy series would otherwise flood the training data with one row per episode, biasing the model toward series with many episodes.

    [Fact]
    public void AddAggregatedSeriesExample_WithContext_ComputesSeriesAffinityFromOtherProgressingSeries()
    {
        // Train/serve parity for SeriesAffinity: when a per-user context is supplied, an aggregated
        // series example is scored against the user's OTHER progressing series (here a sibling Drama
        // series the user is midway through), matching what inference does for a candidate series.
        var (targetId, profile, episodes) = BuildSeriesEpisodes(totalEpisodes: 4, playedEpisodes: 2);

        // Sibling Drama series, also 50% watched, so it is a progressing series similar to the target.
        var siblingId = Guid.NewGuid();
        for (var i = 0; i < 4; i++)
        {
            profile.WatchedItems.Add(new WatchedItemInfo
            {
                ItemId = Guid.NewGuid(),
                SeriesId = siblingId,
                Played = i < 2,
                PlayCount = i < 2 ? 1 : 0,
                LastPlayedDate = new DateTime(2026, 2, 1, 12, 0, 0, DateTimeKind.Utc).AddDays(i),
                Genres = DramaGenre
            });
        }

        var seriesEpisodeCounts = new Dictionary<Guid, int> { [targetId] = 4, [siblingId] = 4 };
        var context = ContentScoring.BuildSeriesAffinityContext(profile, seriesEpisodeCounts);

        var ex = RunAggregatedSeriesExample(episodes, targetId, profile, context);

        Assert.True(
            ex.Features.SeriesAffinity > 0.0,
            $"SeriesAffinity should be positive from the sibling Drama series, got {ex.Features.SeriesAffinity}");
    }

    [Fact]
    public void AddAggregatedSeriesExample_WithContext_SelfExcludesOwnSeries()
    {
        // Self-leakage guard: when the ONLY progressing series is the target itself, affinity must be
        // 0.0 - the series is not allowed to score affinity to itself.
        var (targetId, profile, episodes) = BuildSeriesEpisodes(totalEpisodes: 4, playedEpisodes: 2);

        var seriesEpisodeCounts = new Dictionary<Guid, int> { [targetId] = 4 };
        var context = ContentScoring.BuildSeriesAffinityContext(profile, seriesEpisodeCounts);

        var ex = RunAggregatedSeriesExample(episodes, targetId, profile, context);

        Assert.Equal(0.0, ex.Features.SeriesAffinity);
    }

    [Theory]
    [InlineData(null, 0.9)]
    [InlineData(0.0, 0.9)]
    [InlineData(-2.0, 0.9)]
    [InlineData(double.NaN, 0.9)]
    [InlineData(double.PositiveInfinity, 0.9)]
    [InlineData(double.NegativeInfinity, 0.9)]
    [InlineData(2.0, 0.2)]
    [InlineData(10.0, 1.0)]
    [InlineData(12.0, 1.0)]
    public void AddAggregatedSeriesExample_ParentRatingPrecedenceRejectsInvalidValuesAndPreservesEpisodeFallback(double? parentRating, double expected)
    {
        var (seriesId, profile, episodes) = BuildSeriesEpisodes(totalEpisodes: 2, playedEpisodes: 2);
        foreach (var episode in episodes)
        {
            episode.UserRating = 9.0;
        }

        var context = ContentScoring.BuildSeriesAffinityContext(profile, new Dictionary<Guid, int> { [seriesId] = 2 });

        var example = RunAggregatedSeriesExample(episodes, seriesId, profile, context, parentRating);

        Assert.Equal(expected, example.Label);
        Assert.True(example.IsObserved);
        Assert.Equal(0.5, example.Features.UserRatingScore);
        Assert.False(example.Features.HasUserInteraction);
    }

    private static TrainingExample RunAggregatedSeriesExample(
        List<WatchedItemInfo> episodes,
        Guid seriesId,
        UserWatchProfile profile,
        ContentScoring.SeriesAffinityContext context,
        double? parentRating = null)
    {
        var examples = new List<TrainingExample>();
        var genrePreferences = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["Drama"] = 1.0 };
        var exposure = BuildExposure(genrePreferences, profile);

        TrainingFeatureComputer.AddAggregatedSeriesExample(
            examples,
            episodes,
            seriesId,
            profile,
            new TrainingFeatureComputer.SeriesFeatureInputs { GenrePreferences = genrePreferences, GenreExposure = exposure, AvgYear = 2020,
                OrganicFallbackTimestamp = DateTime.UtcNow, SeriesAffinityContext = context, ParentSeriesRating = parentRating });

        return Assert.Single(examples);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NewPartialEpisodeCannotRenewAnOldCompletedOrRatedSeriesOutcome(bool rated)
    {
        var (series, profile, episodes) = BuildSeriesEpisodes(totalEpisodes: 2, playedEpisodes: 1);
        var old = DateTime.UtcNow.AddDays(-365);
        var recent = DateTime.UtcNow.AddDays(-1);
        episodes[0].LastPlayedDate = old;
        episodes[0].ConfirmedCompletedAtUtc = old;
        episodes[0].UserRating = rated ? 9 : null;
        episodes[1].LastPlayedDate = recent;
        episodes[1].PlaybackPositionTicks = 10;
        episodes[1].RuntimeTicks = 100;
        var context = ContentScoring.BuildSeriesAffinityContext(profile, new Dictionary<Guid, int> { [series] = 2 });
        var example = RunAggregatedSeriesExample(episodes, series, profile, context);
        Assert.Equal(recent, example.GeneratedAtUtc);
        Assert.Equal(rated ? (DateTime?)null : old, example.OutcomeAtUtc);
        Assert.Equal(recent, example.PredictionAtUtc);
        Assert.Equal(rated, example.HasUnknownOutcomeAge);
        Assert.Null(example.Choice);
        Assert.Null(example.FittingOpportunity);
        Assert.False(example.HasRecommendationUtilityProof);
        if (!rated) Assert.Equal(.5, example.ComputeTemporalWeight(old.AddDays(90)), 12);
        Assert.Equal(PredictionOrigin.Library, example.PredictionOrigin);
    }

    [Fact]
    public void UndatedParentRatingCannotBorrowTheLatestEpisodeClock()
    {
        var (series, profile, episodes) = BuildSeriesEpisodes(totalEpisodes: 2, playedEpisodes: 2);
        var context = ContentScoring.BuildSeriesAffinityContext(profile, new Dictionary<Guid, int> { [series] = 2 });
        var example = RunAggregatedSeriesExample(episodes, series, profile, context, parentRating: 9);
        Assert.Equal(.9, example.Label);
        Assert.Equal(episodes.Max(episode => episode.LastPlayedDate), example.GeneratedAtUtc);
        Assert.Null(example.OutcomeAtUtc);
        Assert.True(example.HasUnknownOutcomeAge);
        Assert.True(example.ComputeEffectiveWeight() >= LearnedScoringStrategy.MinSampleWeight);
        Assert.Equal(0, example.CompletionProofVersion);
        Assert.Null(example.Choice);
        Assert.Null(example.FittingOpportunity);
        Assert.False(example.HasRecommendationUtilityProof);
        Assert.Equal(episodes.Max(episode => episode.LastPlayedDate), example.PredictionAtUtc);
    }

    private static PreferenceBuilder.GenreExposureAnalysis BuildExposure(
        Dictionary<string, double> genrePreferences,
        UserWatchProfile profile)
        => PreferenceBuilder.BuildGenreExposureAnalysis(genrePreferences, profile);

    private static (Guid SeriesId, UserWatchProfile Profile, List<WatchedItemInfo> Episodes) BuildSeriesEpisodes(
        int totalEpisodes,
        int playedEpisodes,
        bool anyFavorite = false,
        bool anyPartial = false)
    {
        var seriesId = Guid.NewGuid();
        var profile = new UserWatchProfile { UserId = Guid.NewGuid(), UserName = "series-user" };
        var episodes = new List<WatchedItemInfo>();
        var baseDay = new DateTime(2026, 1, 5, 14, 0, 0, DateTimeKind.Utc); // Monday afternoon
        for (int i = 0; i < totalEpisodes; i++)
        {
            var w = new WatchedItemInfo
            {
                ItemId = Guid.NewGuid(),
                SeriesId = seriesId,
                Played = i < playedEpisodes,
                PlayCount = i < playedEpisodes ? 1 : 0,
                LastPlayedDate = baseDay.AddDays(i),
                ConfirmedCompletedAtUtc = i < playedEpisodes ? baseDay.AddDays(i) : null,
                CompletionEpoch = seriesId,
                CompletionSequence = i + 1,
                Genres = DramaGenre,
                Year = 2020,
                CommunityRating = 8.0f,
                DateCreated = new DateTime(2020, 6, 1, 0, 0, 0, DateTimeKind.Utc)
            };
            if (anyFavorite && i == 0)
            {
                w.IsFavorite = true;
            }

            if (anyPartial && i == 0)
            {
                w.PlaybackPositionTicks = 100_000_000L;
            }

            episodes.Add(w);
            profile.WatchedItems.Add(w);
        }

        return (seriesId, profile, episodes);
    }

    [Fact]
    public void AddAggregatedSeriesExample_AllEpisodesPlayed_EmitsPositiveEngagementLabel()
    {
        var (seriesId, profile, episodes) = BuildSeriesEpisodes(totalEpisodes: 4, playedEpisodes: 4);
        foreach (var episode in episodes) episode.SeriesTags = ["SlowBurn", "PrestigeTV"];
        var examples = new List<TrainingExample>();
        var genrePreferences = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["Drama"] = 1.0 };
        var exposure = BuildExposure(genrePreferences, profile);
        var itemTagsLookup = new Dictionary<Guid, IReadOnlyList<string>>
        {
            [seriesId] = new[] { "SlowBurn", "PrestigeTV" }
        };
        var preferredStudios = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "producer:tmdb:production-company:1" };
        var preferredTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "SlowBurn" };
        var peopleLookup = new Dictionary<Guid, HashSet<string>>
        {
            [seriesId] = new(StringComparer.OrdinalIgnoreCase) { "AliceDirector" }
        };
        var preferredPeopleWeights = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase)
        {
            ["AliceDirector"] = 1.0
        };
        // A non-target Mystery title supports the thematic match without leaking this series'
        // own episodes into its tag or Drama-engagement features.
        profile.WatchedItems.Add(new WatchedItemInfo
        {
            ItemId = Guid.NewGuid(), Played = true, Genres = ["Mystery"], Tags = ["SlowBurn", "PrestigeTV"],
            LastPlayedDate = episodes.Min(episode => episode.LastPlayedDate!.Value).AddDays(-10)
        });
        var creditTime = episodes.Min(episode => episode.LastPlayedDate!.Value).AddDays(-11);
        var originalPrediction = new Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.RecommendationResult
        {
            UserId = profile.UserId, GeneratedAt = creditTime,
            Recommendations = [new() { ItemId = seriesId, ItemType = "Series", Tags = ["SlowBurn", "PrestigeTV"] }]
        };
        var parentCredits = CreditMetadataCapture.Native(new MediaBrowser.Controller.Entities.TV.Series { Id = seriesId },
            [new MediaBrowser.Controller.Entities.PersonInfo { Name = "AliceDirector", Type = Jellyfin.Data.Enums.PersonKind.Director }], creditTime);
        foreach (var episode in episodes) episode.SeriesCredits = parentCredits;
        profile.WatchedItems[^1].Credits = CreditMetadataCapture.Native(new MediaBrowser.Controller.Entities.Movies.Movie { Id = profile.WatchedItems[^1].ItemId },
            [new MediaBrowser.Controller.Entities.PersonInfo { Name = "AliceDirector", Type = Jellyfin.Data.Enums.PersonKind.Director }], creditTime);

        TrainingFeatureComputer.AddAggregatedSeriesExample(
            examples,
            episodes,
            seriesId,
            profile,
            new TrainingFeatureComputer.SeriesFeatureInputs { GenrePreferences = genrePreferences, GenreExposure = exposure, AvgYear = 2020,
                CachedPeopleLookup = peopleLookup, PreferredPeopleWeights = preferredPeopleWeights, PreferredStudios = preferredStudios,
                ItemTagsLookup = itemTagsLookup, PreferredTags = preferredTags, OrganicFallbackTimestamp = DateTime.UtcNow,
                SeriesMetadata = new TrainingFeatureComputer.SeriesMetadata(ProducerMetadata: new Dictionary<Guid, TitleMetadataSnapshot?> { [seriesId] = Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures.TestMockFactory.CreateProducerMetadata(1, "PremiumStudio", "tv", episodes.Max(episode => episode.LastPlayedDate)!.Value.AddMinutes(-1)) }, CandidateTagCapture: (originalPrediction.GeneratedAt, originalPrediction.Recommendations[0].Tags)) });

        var ex = Assert.Single(examples);

        // Fully-played series must produce a positive engagement label (> 0.5).
        Assert.True(ex.Label > 0.5, $"Expected engagement label > 0.5 for fully-watched series, got {ex.Label}.");
        Assert.True(ex.Features.IsSeries);
        // Studio + tag features wired through
        Assert.True(ex.Features.StudioMatch);
        Assert.True(ex.Features.TagSimilarity > 0.0);
        // People similarity must be non-zero because AliceDirector is preferred.
        Assert.True(ex.Features.PeopleSimilarity > 0.0);
        // Series affinity is neutral for aggregated series.
        Assert.Equal(0.0, ex.Features.SeriesAffinity);
        // The aggregated episodes are the user's only Drama history and are excluded from the
        // genre-engagement aggregate to prevent label leakage. With no other Drama history, the three
        // interaction features are neutral by design; the label still reflects the fully-watched series.
        Assert.Equal(0.5, ex.Features.UserRatingScore);
        Assert.False(ex.Features.HasUserInteraction);
        Assert.Equal(0.5, ex.Features.CompletionRatio, 6);
        Assert.Equal(0.0, ex.Features.IsAbandoned, 6);
        // GeneratedAtUtc must be sourced from the most-recently-watched episode.
        Assert.Equal(episodes.Max(e => e.LastPlayedDate!.Value), ex.GeneratedAtUtc);
        // SampleWeight for aggregated series is 0.7 by contract.
        Assert.Equal(0.7, ex.SampleWeight);
    }

    [Fact]
    public void AggregatedSeriesReuseThePreparedHistoricalContentProfileAndKeepDirectCallerFallback()
    {
        var (series, profile, episodes) = BuildSeriesEpisodes(totalEpisodes: 2, playedEpisodes: 2);
        foreach (var row in episodes)
        {
            row.Genres = ["Animation", "Action"];
            row.OfficialRating = "FSK-0";
        }

        var prior = new WatchedItemInfo { ItemId = Guid.NewGuid(), Played = true, LastPlayedDate = episodes.Max(row => row.LastPlayedDate!.Value).AddDays(-1), Genres = ["Animation", "Action"], Tags = ["shounen", "pirate", "friendship"] };
        var priorPlayedAt = Assert.IsType<DateTime>(prior.LastPlayedDate);
        prior.TitleMetadata = new() { FetchedAtUtc = priorPlayedAt.AddHours(-1), Keywords = ["shounen", "pirate", "friendship"] };
        profile.WatchedItems.Add(prior);
        var preferences = new Dictionary<string, double> { ["Animation"] = 1, ["Action"] = 1 };
        var tags = new Dictionary<Guid, IReadOnlyList<string>> { [series] = ["JE Arr Tag: german"] };
        var excluded = ContentScoring.BuildSeriesExcludeSet(series, profile);
        var prepared = ContentFitProfile.Create(profile, tags.GetValueOrDefault, excluded, metadataCutoff: episodes.Max(row => row.LastPlayedDate!.Value));
        TrainingExample Emit(ContentFitProfile? content)
        {
            var output = new List<TrainingExample>();
            TrainingFeatureComputer.AddAggregatedSeriesExample(output, episodes, series, profile,
                new TrainingFeatureComputer.SeriesFeatureInputs { GenrePreferences = preferences, GenreExposure = BuildExposure(preferences, profile), AvgYear = 2020,
                    ItemTagsLookup = tags, OrganicFallbackTimestamp = DateTime.UtcNow, SeriesMetadata = new TrainingFeatureComputer.SeriesMetadata(ContentFit: content) });
            return Assert.Single(output);
        }

        var reused = Emit(prepared);
        var fallback = Emit(null);
        Assert.Equal(fallback.Features.ToVector(), reused.Features.ToVector());
        Assert.Equal(fallback.Label, reused.Label);
        prior.Tags = [];
        prior.TitleMetadata = prior.TitleMetadata with { FetchedAtUtc = episodes.Max(row => row.LastPlayedDate!.Value).AddDays(1) };
        Assert.Equal(reused.Features.GenreSimilarity, Emit(prepared).Features.GenreSimilarity);
        Assert.True(Emit(null).Features.GenreSimilarity > reused.Features.GenreSimilarity);
    }

    [Theory]
    [InlineData(-1, true)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public void AggregatedSeriesUsesOnlyProviderMetadataAvailableAtItsPredictionTime(int acquisitionDays, bool available)
    {
        var (series, profile, episodes) = BuildSeriesEpisodes(totalEpisodes: 2, playedEpisodes: 2);
        var prediction = episodes.Max(row => row.LastPlayedDate!.Value);
        var metadata = new TitleMetadataSnapshot { Keywords = ["pirate", "friendship"], FetchedAtUtc = prediction.AddDays(acquisitionDays) };
        foreach (var row in episodes)
        {
            row.Genres = ["Adventure"];
            row.TitleMetadata = metadata;
        }

        profile.WatchedItems.Add(new WatchedItemInfo { ItemId = Guid.NewGuid(), Played = true, LastPlayedDate = prediction.AddDays(-2), Genres = ["Adventure"], TitleMetadata = metadata });
        var preferences = new Dictionary<string, double> { ["Adventure"] = 1 };
        var output = new List<TrainingExample>();
        TrainingFeatureComputer.AddAggregatedSeriesExample(output, episodes, series, profile,
            new TrainingFeatureComputer.SeriesFeatureInputs { GenrePreferences = preferences, GenreExposure = BuildExposure(preferences, profile), AvgYear = 2020, OrganicFallbackTimestamp = DateTime.UtcNow });
        var example = Assert.Single(output);
        if (available)
        {
            // The supporting watch is two days old at prediction, independent of
            // the later training clock or the provider's metadata refresh time.
            Assert.Equal(Math.Pow(.5, 2.0 / EngineConstants.GenreDecayHalfLifeDays), example.Features.ContentFitSupport!.Value, precision: 12);
            Assert.Equal(1, example.Features.ContentFitAffinity);
        }
        else
        {
            Assert.Null(example.Features.ContentFitSupport);
        }
        Assert.Equal(available, example.Features.ContentTasteKey.HasValue);
        Assert.Equal(prediction, example.GeneratedAtUtc);
        Assert.Equal(41, example.Features.ToVector().Length);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PreparedContentFitCannotLetMissingProducerPreferencesLearnFromTheTargetSeries(bool matchingPrior)
    {
        var (series, profile, episodes) = BuildSeriesEpisodes(totalEpisodes: 2, playedEpisodes: 2);
        var prediction = episodes.Max(row => row.LastPlayedDate!.Value);
        var metadata = new TitleMetadataSnapshot
        {
            TmdbId = 20, MediaType = "tv", FetchedAtUtc = prediction.AddDays(-4),
            ProductionCompanies = [new("tmdb", ProducerEvidence.CompanyKind, 70, "Company")]
        };
        foreach (var episode in episodes) { episode.SeriesTmdbId = 20; episode.TitleMetadata = metadata; }
        profile.WatchedItems.Add(new WatchedItemInfo
        {
            ItemId = Guid.NewGuid(), ItemType = "Episode", SeriesId = series, SeriesTmdbId = 20, Played = true,
            LastPlayedDate = prediction.AddDays(-2), Genres = ["Drama"], TitleMetadata = metadata
        });
        profile.WatchedItems.Add(new WatchedItemInfo
        {
            ItemId = Guid.NewGuid(), ItemType = "Movie", TmdbId = 10, Played = true, LastPlayedDate = prediction.AddDays(-3), Genres = ["Drama"],
            TitleMetadata = metadata with { TmdbId = 10, MediaType = "movie", ProductionCompanies = [new("tmdb", ProducerEvidence.CompanyKind, matchingPrior ? 70 : 71, "Company")] }
        });
        var excluded = ContentScoring.BuildSeriesExcludeSet(series, profile);
        var prepared = ContentFitProfile.Create(TrainingHistory.Before(profile, prediction, excluded), metadataCutoff: prediction);
        var original = System.Text.Json.JsonSerializer.Serialize(profile);
        TrainingExample Emit(ContentFitProfile? content)
        {
            var output = new List<TrainingExample>();
            var preferences = new Dictionary<string, double> { ["Drama"] = 1 };
            TrainingFeatureComputer.AddAggregatedSeriesExample(output, episodes, series, profile, new TrainingFeatureComputer.SeriesFeatureInputs
            {
                GenrePreferences = preferences, GenreExposure = BuildExposure(preferences, profile), OrganicFallbackTimestamp = prediction,
                SeriesMetadata = new TrainingFeatureComputer.SeriesMetadata(ContentFit: content, Credits: CreditPreferenceProfile.Empty)
            });
            return Assert.Single(output);
        }

        var fallback = Emit(null);
        var reused = Emit(prepared);
        var weight = Math.Exp(-3 * Math.Log(2) / EngineConstants.GenreDecayHalfLifeDays);
        Assert.Equal(matchingPrior ? weight / (1 + weight) : 0, reused.Features.ProducerAffinity!.Value, precision: 12);
        Assert.Equal(fallback.Features.ProducerAffinity, reused.Features.ProducerAffinity);
        Assert.Equal(fallback.Label, reused.Label);
        Assert.Equal(prediction, reused.GeneratedAtUtc);
        Assert.Equal(original, System.Text.Json.JsonSerializer.Serialize(profile));
    }

    [Theory]
    [InlineData(-1, true)]
    [InlineData(1, false)]
    public void AggregateFallbackAndPreparedHistoryRejectFutureMetadataOnOtherHistoricalTitles(int acquiredDays, bool available)
    {
        var (series, profile, episodes) = BuildSeriesEpisodes(totalEpisodes: 2, playedEpisodes: 2);
        var prediction = episodes.Max(row => row.LastPlayedDate!.Value);
        var known = new TitleMetadataSnapshot { Keywords = ["pirate", "friendship"], FetchedAtUtc = prediction.AddDays(-1) };
        foreach (var episode in episodes) { episode.Genres = ["Adventure"]; episode.TitleMetadata = known; }
        var prior = new WatchedItemInfo { ItemId = Guid.NewGuid(), ItemType = "Movie", Played = true, LastPlayedDate = prediction.AddDays(-3), Genres = ["Adventure"], TitleMetadata = known with { FetchedAtUtc = prediction.AddDays(acquiredDays) } };
        profile.WatchedItems.Add(prior);
        var preferences = new Dictionary<string, double> { ["Adventure"] = 1 };
        var direct = new List<TrainingExample>();
        TrainingFeatureComputer.AddAggregatedSeriesExample(direct, episodes, series, profile,
            new TrainingFeatureComputer.SeriesFeatureInputs { GenrePreferences = preferences, GenreExposure = BuildExposure(preferences, profile), AvgYear = 2020, OrganicFallbackTimestamp = prediction });
        var expected = Assert.Single(direct);
        Assert.Equal(available, expected.Features.ContentTasteKey.HasValue);
        var prepared = TrainingDataBuilder.BuildExamples([], [profile], TestContext.Current.CancellationToken).Examples;
        var seriesExample = Assert.Single(prepared, row => row.Features.IsSeries);
        Assert.Equal(available, seriesExample.Features.ContentTasteKey.HasValue);
        Assert.Equal(prediction.AddDays(acquiredDays), prior.TitleMetadata.FetchedAtUtc);
    }

    [Fact]
    public void AnEmptyAggregatedSeriesCannotInventMetadataOrAnObservedOutcome()
    {
        var profile = new UserWatchProfile { UserId = Guid.NewGuid() };
        var context = ContentScoring.BuildSeriesAffinityContext(profile, new Dictionary<Guid, int>());
        var example = RunAggregatedSeriesExample([], Guid.NewGuid(), profile, context);
        Assert.False(example.IsObserved);
        Assert.False(example.Features.HasGenreEvidence);
        Assert.False(example.Features.HasContentMetadata);
        Assert.Null(example.Features.ContentFitSupport);
        Assert.Null(example.Features.ContentTasteKey);
    }

    [Fact]
    public void AddAggregatedSeriesExample_FavoriteOnlyNoPlayback_UsesFavoriteLabel()
    {
        // When a series has zero played episodes but at least one favourite, the label must be 0.65 (explicit-interest signal) - NOT the abandoned label (0.0).
        var (seriesId, profile, episodes) = BuildSeriesEpisodes(
            totalEpisodes: 3, playedEpisodes: 0, anyFavorite: true, anyPartial: false);
        var examples = new List<TrainingExample>();
        var genrePreferences = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["Drama"] = 1.0 };
        var exposure = BuildExposure(genrePreferences, profile);

        TrainingFeatureComputer.AddAggregatedSeriesExample(
            examples,
            episodes,
            seriesId,
            profile,
            new TrainingFeatureComputer.SeriesFeatureInputs { GenrePreferences = genrePreferences, GenreExposure = exposure, AvgYear = 2020, OrganicFallbackTimestamp = DateTime.UtcNow });

        var example = Assert.Single(examples);
        Assert.Equal(0.65, example.Label);
    }

    [Fact]
    public void AddAggregatedSeriesExample_UnfinishedPlayback_IsNotObservedRejection()
    {
        // Playback progress without a completed play, favorite or rating is censored, not rejection.
        var (seriesId, profile, episodes) = BuildSeriesEpisodes(
            totalEpisodes: 3, playedEpisodes: 0, anyFavorite: false, anyPartial: true);
        var examples = new List<TrainingExample>();
        var genrePreferences = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["Drama"] = 1.0 };
        var exposure = BuildExposure(genrePreferences, profile);

        TrainingFeatureComputer.AddAggregatedSeriesExample(
            examples,
            episodes,
            seriesId,
            profile,
            new TrainingFeatureComputer.SeriesFeatureInputs { GenrePreferences = genrePreferences, GenreExposure = exposure, AvgYear = 2020, OrganicFallbackTimestamp = DateTime.UtcNow });

        var example = Assert.Single(examples);
        Assert.False(example.IsObserved);
        Assert.Empty(TrainingMath.FilterEffectiveExamples(examples, DateTime.UtcNow, 0.01));
    }

    [Fact]
    public void AddAggregatedSeriesExample_UsesMostRecentEpisodeAsTemporalAnchor()
    {
        // The temporal features (DayOfWeekAffinity / HourOfDayAffinity / IsWeekend) must be derived from the most-recently-watched episode.
        var seriesId = Guid.NewGuid();
        var profile = new UserWatchProfile { UserId = Guid.NewGuid(), UserName = "spread-user" };
        var episodes = new List<WatchedItemInfo>();
        var oldest = new DateTime(2025, 1, 1, 10, 0, 0, DateTimeKind.Utc);   // 4am ish
        var newest = new DateTime(2026, 2, 15, 22, 30, 0, DateTimeKind.Utc); // evening bucket

        for (int i = 0; i < 3; i++)
        {
            var w = new WatchedItemInfo
            {
                ItemId = Guid.NewGuid(),
                SeriesId = seriesId,
                Played = true,
                PlayCount = 1,
                LastPlayedDate = i switch { 0 => oldest, 1 => oldest.AddMonths(1), _ => newest },
                ConfirmedCompletedAtUtc = i switch { 0 => oldest, 1 => oldest.AddMonths(1), _ => newest },
                CompletionEpoch = seriesId,
                CompletionSequence = i + 1,
                Genres = DramaGenre
            };
            episodes.Add(w);
            profile.WatchedItems.Add(w);
        }

        var examples = new List<TrainingExample>();
        var genrePreferences = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["Drama"] = 1.0 };
        var exposure = BuildExposure(genrePreferences, profile);

        TrainingFeatureComputer.AddAggregatedSeriesExample(
            examples,
            episodes,
            seriesId,
            profile,
            new TrainingFeatureComputer.SeriesFeatureInputs { GenrePreferences = genrePreferences, GenreExposure = exposure, AvgYear = 2020, OrganicFallbackTimestamp = DateTime.UtcNow });

        var example = Assert.Single(examples);
        Assert.Equal(newest, example.GeneratedAtUtc);
    }

    [Fact]
    public void AddAggregatedSeriesExample_NoStudioOverlap_LeavesStudioMatchFalse()
    {
        // Wire-check: when preferredStudios is empty, StudioMatch must be false - never
        // silently true. An accidental `preferredStudios.Any()` inversion could
        // flip the sign.
        var (seriesId, profile, episodes) = BuildSeriesEpisodes(totalEpisodes: 2, playedEpisodes: 2);
        var examples = new List<TrainingExample>();
        var genrePreferences = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["Drama"] = 1.0 };
        var exposure = BuildExposure(genrePreferences, profile);
        var preferredStudios = new HashSet<string>(StringComparer.OrdinalIgnoreCase); // deliberately empty

        TrainingFeatureComputer.AddAggregatedSeriesExample(
            examples,
            episodes,
            seriesId,
            profile,
            new TrainingFeatureComputer.SeriesFeatureInputs { GenrePreferences = genrePreferences, GenreExposure = exposure, AvgYear = 2020,
                PreferredStudios = preferredStudios, OrganicFallbackTimestamp = DateTime.UtcNow });

        var example = Assert.Single(examples);
        Assert.False(example.Features.StudioMatch);
        Assert.Equal(0.0, example.Features.TagSimilarity);
    }

    [Fact]
    public void AddAggregatedSeriesExample_AggregatesEpisodeContentFieldsIntoSeriesAffinities()
    {
        // The four per-episode content fields (franchise, production countries, inherited tags, writers) must be aggregated across episodes and scored against the user's preference maps.
        var (seriesId, profile, episodes) = BuildSeriesEpisodes(totalEpisodes: 3, playedEpisodes: 3);

        episodes[0].TmdbCollectionName = "MarvelVerse"; // franchise: first non-empty name wins
        episodes[0].ProductionCountries = new[] { "US" };
        episodes[1].ProductionCountries = new[] { "GB" };
        episodes[0].InheritedTags = new[] { "Superhero" };
        episodes[1].InheritedTags = new[] { "Sequel" };
        episodes[0].WriterNames = new[] { "WriterA" };
        episodes[1].WriterNames = new[] { "WriterB" };
        var creditTime = episodes.Min(episode => episode.LastPlayedDate!.Value).AddDays(-11);
        var parentCredits = CreditMetadataCapture.Native(new MediaBrowser.Controller.Entities.TV.Series { Id = seriesId, ProductionLocations = ["US", "GB"] },
            [new MediaBrowser.Controller.Entities.PersonInfo { Name = "WriterA", Type = Jellyfin.Data.Enums.PersonKind.Writer }, new MediaBrowser.Controller.Entities.PersonInfo { Name = "WriterB", Type = Jellyfin.Data.Enums.PersonKind.Writer }], creditTime);
        foreach (var episode in episodes)
        {
            episode.SeriesCredits = parentCredits;
            episode.Credits = CreditMetadataCapture.Native(new MediaBrowser.Controller.Entities.TV.Episode { Id = episode.ItemId, ProductionLocations = episode.ProductionCountries.ToArray() }, null, creditTime);
        }

        var priorId = Guid.NewGuid();
        profile.WatchedItems.Add(new WatchedItemInfo { ItemId = priorId, ItemType = "Movie", Played = true, LastPlayedDate = creditTime.AddDays(1),
            Credits = CreditMetadataCapture.Native(new MediaBrowser.Controller.Entities.Movies.Movie { Id = priorId },
                [new MediaBrowser.Controller.Entities.PersonInfo { Name = "WriterA", Type = Jellyfin.Data.Enums.PersonKind.Writer }], creditTime) });

        var examples = new List<TrainingExample>();
        var genrePreferences = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["Drama"] = 1.0 };
        var exposure = BuildExposure(genrePreferences, profile);

        var preferredFranchises = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["MarvelVerse"] = 1.0 };
        var preferredCountries = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["US"] = 1.0 };
        var preferredInheritedTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "Superhero" };
        var preferredWriterWeights = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase) { ["WriterA"] = 1.0 };

        TrainingFeatureComputer.AddAggregatedSeriesExample(
            examples,
            episodes,
            seriesId,
            profile,
            new TrainingFeatureComputer.SeriesFeatureInputs { GenrePreferences = genrePreferences, GenreExposure = exposure, AvgYear = 2020,
                PreferredFranchises = preferredFranchises, PreferredCountries = preferredCountries, PreferredInheritedTags = preferredInheritedTags,
                PreferredWriterWeights = preferredWriterWeights, OrganicFallbackTimestamp = DateTime.UtcNow });

        var ex = Assert.Single(examples);

        // Each affinity would collapse to 0.0 if its aggregation loop body were skipped.
        Assert.True(ex.Features.FranchiseAffinity > 0.0, "Franchise name was not captured from episode 0.");
        Assert.True(ex.Features.ProductionLocationAffinity > 0.0, "Production countries were not aggregated across episodes.");
        Assert.True(ex.Features.InheritedTagSimilarity > 0.0, "Inherited tags were not aggregated across episodes.");
        Assert.True(ex.Features.WriterAffinity > 0.0, "Writer names were not aggregated across episodes.");
    }
}
