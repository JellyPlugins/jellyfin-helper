using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;

/// <summary>
///     Builds a CandidateFeatures vector from external TMDb metadata.
/// </summary>
internal static class ExternalCandidateFeatureBuilder
{
    private const int MinPeopleForFullScore = 5;

    private const double PopularityNormalizationCap = 200.0;

    private static readonly System.Runtime.CompilerServices.ConditionalWeakTable<TmdbDiscoverItem, SupplierInputs> IndependentInputs = new();

    /// <summary>
    ///     Builds a feature vector from a TMDb discover item and user preferences.
    /// </summary>
    /// <param name="candidate">The TMDb discover item.</param>
    /// <param name="genrePreferences">Genre preference vector.</param>
    /// <param name="preferredPeople">Preferred people set.</param>
    /// <param name="avgYear">Average watched year.</param>
    /// <param name="genreExposure">Prebuilt genre exposure analysis.</param>
    /// <param name="profile">The user's watch profile. When supplied, the genre-engagement features (familiarity, average completion, abandon rate) are computed so discovery inference matches DiscoveryFeedbackExampleBuilder training. When null they stay neutral.</param>
    /// <param name="featureMeans">
    ///     Optional per-feature training-set means. When supplied, the features that cannot be computed for an
    ///     external (TMDb) candidate are imputed to their training-set mean instead of an arbitrary 0/0.5
    ///     constant, so under standardization they land at ~0 ("no information") rather than biasing the
    ///     score. Null (no trained model yet) keeps the legacy neutral constants.
    /// </param>
    /// <returns>A populated feature vector.</returns>
    internal static CandidateFeatures Build(
        TmdbDiscoverItem candidate,
        Dictionary<string, double> genrePreferences,
        HashSet<string> preferredPeople,
        double avgYear,
        PreferenceBuilder.GenreExposureAnalysis genreExposure,
        UserWatchProfile? profile = null,
        IReadOnlyList<double>? featureMeans = null)
    {
        var referenceTimeUtc = profile?.CreditMetadataCutoffUtc ?? DateTime.UtcNow;
        return Build(candidate, new Context
        {
            GenrePreferences = genrePreferences,
            PreferredPeople = preferredPeople,
            AverageYear = avgYear,
            GenreExposure = genreExposure,
            User = PrepareUserContext(profile, referenceTimeUtc),
            ReferenceTimeUtc = referenceTimeUtc,
            MetadataCutoffUtc = profile?.CreditMetadataCutoffUtc,
            IsWeekend = TemporalFeatures.ResolveIsWeekend(profile ?? new UserWatchProfile(), referenceTimeUtc),
            FeatureMeans = featureMeans
        });
    }

    /// <summary>Builds one vector from user metadata prepared once for the scoring pass.</summary>
    /// <param name="candidate">The actual external candidate metadata.</param>
    /// <param name="context">Shared numerical inputs, preferences and known collection counts.</param>
    /// <returns>A populated feature vector.</returns>
    internal static CandidateFeatures Build(TmdbDiscoverItem candidate, Context context)
    {
        ArgumentNullException.ThrowIfNull(candidate);
        ArgumentNullException.ThrowIfNull(context);
        var genrePreferences = context.GenrePreferences;
        var preferredPeople = context.PreferredPeople;
        var genreExposure = context.GenreExposure;
        var userContext = context.User;
        ArgumentNullException.ThrowIfNull(genrePreferences);
        ArgumentNullException.ThrowIfNull(preferredPeople);
        ArgumentNullException.ThrowIfNull(genreExposure);

        // Ensure case insensitive matching.
        if (preferredPeople.Count > 0 && preferredPeople.Comparer != StringComparer.OrdinalIgnoreCase)
        {
            preferredPeople = new HashSet<string>(preferredPeople, StringComparer.OrdinalIgnoreCase);
        }

        var metadata = CurrentMetadata(candidate, context);
        var genres = ResolveScoringGenres(candidate, context, metadata);
        var keywords = ResolveScoringKeywords(candidate, context, metadata);
        var rating = candidate.VoteAverageValue ?? metadata?.CommunityRating;

        // Genre-engagement package, computed on the same basis as discovery training so the model
        // scores the signal it was trained on. External candidates are never in the watch set, so no
        // self-exclusion is needed (mirrors a genuine unseen candidate at inference).
        var (familiarity, genreAvgCompletion, genreAbandonRate) = userContext.Engagement is not null
            ? ContentScoring.ComputeGenreEngagement(genres, userContext.Engagement)
            : (0.0, 0.5, 0.0);
        var userRatingScore = userContext.Engagement is not null
            ? ContentScoring.ComputeGenreRatingScore(genres, userContext.Engagement)
            : 0.5;

        var features = new CandidateFeatures
        {
            FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion,
            HasPersonGenreMetadata = false,
            HasWriterGenreMetadata = false,
            IsExternalCandidate = true,
            HasGenreEvidence = genres.Count > 0 && genrePreferences.Count > 0,
            GenreSimilarity = SimilarityComputer.ComputeGenreSimilarity(genres, genrePreferences),
            CombinedCriticScore = rating.HasValue ? Math.Clamp(rating.Value / 10.0, 0.0, 1.0) : 0.5,
            HasRatingMetadata = rating.HasValue,
            RecencyScore = !candidate.ReleaseDateFromYear && candidate.EffectiveReleaseDate is { } releaseDate && releaseDate != default
                ? ContentScoring.ComputeRecencyScore(releaseDate, context.ReferenceTimeUtc)
                : .5,
            HasRecencyMetadata = !candidate.ReleaseDateFromYear && candidate.EffectiveReleaseDate is { } date && date != default,
            HasYearMetadata = (candidate.EffectiveReleaseDate?.Year ?? candidate.SourceYear) is >= 1 and <= 9999,
            HasLibraryAddedMetadata = false,
            YearProximityScore = ContentScoring.ComputeYearProximity(
                candidate.EffectiveReleaseDate?.Year ?? candidate.SourceYear, context.AverageYear),
            GenreCount = genres.Count,
            IsSeries = string.Equals(candidate.MediaType, "tv", StringComparison.OrdinalIgnoreCase),
            PopularityScore = NormalizePopularity(candidate.Popularity),
            HasPopularityMetadata = candidate.HasPopularityMetadata,
            PeopleSimilarity = ComputePeopleSimilarity(candidate, preferredPeople),
            HasPeopleMetadata = candidate.KnownPeople is not null,
            CollaborativeScore = 0.5,
            UserRatingScore = userRatingScore,
            HasUserInteraction = familiarity > 0.0,
            CompletionRatio = genreAvgCompletion,
            IsAbandoned = genreAbandonRate,
            StudioMatch = false,
            SeriesProgressionBoost = 0.0,
            DayOfWeekAffinity = 0.5,
            HourOfDayAffinity = 0.5,
            IsWeekend = context.IsWeekend,
            TagSimilarity = 0.0,
            LibraryAddedRecency = 0.5,
            ContentNearestNeighborScore = 0.0,
            LanguageAffinity = 0.5,
            SubtitleLanguageAffinity = 0.5,
            CollectionProgressionBoost = 0.0,

            FranchiseAffinity = 0.0,
            ProductionLocationAffinity = 0.0,
            InheritedTagSimilarity = 0.0,
            SeriesCompletability = 0.5,
            WriterAffinity = 0.0,
            BillingWeightedPeople = 0.0,
            GenreStudioIdfPrior = 0.0
        };
        var (underexposure, dominanceRatio, affinityGap) =
            PreferenceBuilder.ComputeGenreExposureFeatures(genres, genreExposure);
        features.GenreUnderexposure = underexposure;
        features.GenreDominanceRatio = dominanceRatio;
        features.GenreAffinityGap = affinityGap;

        ApplyAvailableMetadata(features, candidate, userContext, context.WatchedCollections, context, genres, keywords);
        ApplyCreditMetadata(features, candidate, context, preferredPeople, genres, keywords, metadata);
        userContext.ContentFit.Apply(features, genres, keywords, null, genrePreferences, metadata);
        return features;
    }

    private static void ApplyCreditMetadata(CandidateFeatures features, TmdbDiscoverItem candidate, Context context, IReadOnlySet<string> preferredPeople, IReadOnlyList<string> genres, IReadOnlyList<string>? keywords, TitleMetadataSnapshot? metadata)
    {
        var userContext = context.User;
        if (candidate.Credits is { } credits)
        {
            var profile = userContext.CreditProfile;
            var preferences = profile is not null && profile.WatchedItems.Any(row => row.Credits is not null || row.SeriesCredits is not null)
                ? CreditPreferenceProfile.Create(profile, new Dictionary<Guid, CreditMetadataSnapshot> { [Guid.Empty] = credits }, context.ReferenceTimeUtc)
                : CreditPreferenceProfile.Legacy(preferredPeople, credits);
            preferences.Apply(features, credits, genres, metadata, keywords);
        }

        // The normalized score is nonnegative: only the absence of a positive
        // typed person/director match permits observed-empty names to establish zero.
        if (candidate.KnownPeople is { Count: 0 } && features.PeopleSimilarity <= 0)
        {
            features.PersonGenreAffinity = 0;
            features.HasPersonGenreMetadata = true;
            features.MarkExternalFeatureKnown(FeatureIndex.PeopleGenreInteraction);
        }
    }

    /// <summary>Uses mapped provider IDs first, with the same source-label fallback for scoring, display and reasons.</summary>
    /// <param name="candidate">Actual candidate genre evidence.</param>
    /// <returns>Canonical candidate genres; unknown remains empty.</returns>
    internal static List<string> ResolveGenres(TmdbDiscoverItem candidate)
    {
        var mapped = GenreNormalizer.Set(TmdbGenreMap.ToJellyfinGenres(candidate.GenreIds)).ToList();
        return mapped.Count > 0 ? mapped : GenreNormalizer.Set(candidate.SourceGenres).ToList();
    }

    internal static void CaptureSupplierInputs(TmdbDiscoverItem candidate)
        => IndependentInputs.GetValue(candidate, item => new SupplierInputs(
            item.HasIndependentGenreIds ? item.GenreIds.ToArray() : [],
            item.SourceGenres?.ToArray(),
            item.TitleMetadata?.Keywords is null ? item.KnownKeywords?.ToArray() : null));

    internal static List<string> ResolveScoringGenres(TmdbDiscoverItem candidate, Context context, TitleMetadataSnapshot? metadata)
    {
        var independent = IndependentInputs.TryGetValue(candidate, out var inputs) ? inputs : null;
        var ids = metadata?.GenreIds?.ToArray() ?? independent?.GenreIds ?? (candidate.HasIndependentGenreIds ? candidate.GenreIds.ToArray() : []);
        var mapped = GenreNormalizer.Set(TmdbGenreMap.ToJellyfinGenres(ids)).ToList();
        var labels = independent?.Genres ?? (context.MetadataAtReference is null ? candidate.SourceGenres : null);
        return mapped.Count > 0 ? mapped : GenreNormalizer.Set((labels ?? []).Concat(metadata?.SourceGenres?.ToArray() ?? [])).ToList();
    }

    private static IReadOnlyList<string>? ResolveScoringKeywords(TmdbDiscoverItem candidate, Context context, TitleMetadataSnapshot? metadata)
    {
        IReadOnlyList<string>? independent;
        if (IndependentInputs.TryGetValue(candidate, out var inputs))
        {
            independent = inputs.Keywords;
        }
        else
        {
            independent = context.MetadataAtReference is null ? candidate.KnownKeywords : null;
        }

        if (metadata?.Keywords is not { } keywords)
        {
            return independent;
        }

        return independent is null ? keywords.ToArray() : independent.Concat(keywords).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    /// <summary>
    ///     Overwrites the features that cannot be computed for an external (TMDb) candidate with their
    ///     training-set means, so a discovery candidate is scored against the distribution the model was
    ///     trained on rather than an arbitrary 0/0.5 constant. Only the continuous placeholder features are
    ///     imputed; the two boolean placeholders (StudioMatch, IsWeekend) stay false because they cannot
    ///     carry a fractional mean through their bool property and false is the genuinely-correct value for
    ///     an unknown candidate (no studio-match signal; IsWeekend is request-time context, not a candidate
    ///     property). Computed features (including observed people matches and non-matches) are never
    ///     touched; absent provider credits use the people mean. A null <paramref name="featureMeans" /> leaves the legacy
    ///     neutral constants in place.
    /// </summary>
    /// <param name="features">The feature vector to impute in place.</param>
    /// <param name="featureMeans">Per-feature training-set means, or null to skip imputation.</param>
    internal static void ApplyMeanImputation(
        CandidateFeatures features,
        IReadOnlyList<double>? featureMeans)
    {
        ArgumentNullException.ThrowIfNull(features);

        // Earlier callers may explicitly reconstruct legacy scalar placeholders.
        // Current inputs retain raw evidence; each predictor owns its imputation.
        if (features.FeatureDerivationVersion >= 3 || featureMeans is null || featureMeans.Count != CandidateFeatures.FeatureCount)
        {
            return;
        }

        if (features.HasRatingMetadata == false)
        {
            var mean = featureMeans[(int)FeatureIndex.CombinedCriticScore];
            features.CombinedCriticScore = double.IsFinite(mean) ? Math.Clamp(mean, 0, 1) : 0.5;
        }

        if (features.HasPopularityMetadata == false)
        {
            var mean = featureMeans[(int)FeatureIndex.PopularityScore];
            features.PopularityScore = double.IsFinite(mean) ? Math.Clamp(mean, 0, 1) : 0.0;
        }

        features.CollaborativeScore = featureMeans[(int)FeatureIndex.CollaborativeScore];
        features.SeriesProgressionBoost = featureMeans[(int)FeatureIndex.SeriesProgressionBoost];
        features.DayOfWeekAffinity = featureMeans[(int)FeatureIndex.DayOfWeekAffinity];
        features.HourOfDayAffinity = featureMeans[(int)FeatureIndex.HourOfDayAffinity];
        if (features.HasPeopleMetadata == false && !features.IsExternalFeatureKnown(FeatureIndex.PeopleSimilarity))
        {
            features.PeopleSimilarity = featureMeans[(int)FeatureIndex.PeopleSimilarity];
        }

        if (!features.IsExternalFeatureKnown(FeatureIndex.TagSimilarity))
        {
            features.TagSimilarity = featureMeans[(int)FeatureIndex.TagSimilarity];
        }

        features.LibraryAddedRecency = featureMeans[(int)FeatureIndex.LibraryAddedRecency];
        features.ContentNearestNeighborScore = featureMeans[(int)FeatureIndex.ContentNearestNeighborScore];
        features.LanguageAffinity = featureMeans[(int)FeatureIndex.LanguageAffinity];
        features.SubtitleLanguageAffinity = featureMeans[(int)FeatureIndex.SubtitleLanguageAffinity];
        if (!features.IsExternalFeatureKnown(FeatureIndex.CollectionProgressionBoost))
        {
            features.CollectionProgressionBoost = featureMeans[(int)FeatureIndex.CollectionProgressionBoost];
        }

        if (!features.IsExternalFeatureKnown(FeatureIndex.FranchiseAffinity))
        {
            features.FranchiseAffinity = featureMeans[(int)FeatureIndex.FranchiseAffinity];
        }

        features.ProductionLocationAffinity = featureMeans[(int)FeatureIndex.ProductionLocationAffinity];
        features.InheritedTagSimilarity = featureMeans[(int)FeatureIndex.InheritedTagSimilarity];
        features.SeriesCompletability = featureMeans[(int)FeatureIndex.SeriesCompletability];
        if (!features.IsExternalFeatureKnown(FeatureIndex.WriterAffinity))
        {
            features.WriterAffinity = featureMeans[(int)FeatureIndex.WriterAffinity];
        }

        if (!features.IsExternalFeatureKnown(FeatureIndex.BillingWeightedPeople))
        {
            features.BillingWeightedPeople = featureMeans[(int)FeatureIndex.BillingWeightedPeople];
        }

        features.GenreStudioIdfPrior = featureMeans[(int)FeatureIndex.GenreStudioIdfPrior];
    }

    /// <summary>Prepares personal metadata once, using the same eligible rows and own tags as local training.</summary>
    /// <param name="profile">The current user's watch profile, or null for metadata-only scoring.</param>
    /// <param name="referenceTimeUtc">One captured scoring-pass instant, or null to capture it here.</param>
    /// <returns>Detached lookup sets and cached engagement measurements.</returns>
    internal static UserContext PrepareUserContext(UserWatchProfile? profile, DateTime? referenceTimeUtc = null)
    {
        var reference = referenceTimeUtc ?? profile?.CreditMetadataCutoffUtc ?? DateTime.UtcNow;
        var credits = profile is null ? null : CreditPreferenceProfile.Create(profile, referenceTimeUtc: reference);
        return new UserContext(
            profile is null ? new Dictionary<string, double>() : PreferenceBuilder.BuildFranchisePreferenceVector(profile, reference),
            profile is null ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : PreferenceBuilder.BuildTagPreferenceSet(profile, []),
            profile is null ? new HashSet<string>(StringComparer.OrdinalIgnoreCase) : ProducerEvidence.Preferences(profile, atUtc: profile.CreditMetadataCutoffUtc ?? reference, freshnessReferenceUtc: reference),
            profile is null ? null : ContentScoring.BuildGenreEngagementContext(profile))
        {
            ContentFit = ContentFitProfile.Create(profile, referenceTimeUtc: reference),
            CreditProfile = profile,
            HasPeoplePreferences = credits?.HasPeoplePreferences == true,
            HasWriterPreferences = credits?.HasWriterPreferences == true,
            Countries = profile is null ? new Dictionary<string, double>() : PreferenceBuilder.BuildProductionCountryPreferenceVector(profile, reference),
            ProducerPreferences = profile is null ? ProducerPreferenceProfile.Empty : ProducerPreferenceProfile.Create(profile, null, reference, profile.CreditMetadataCutoffUtc)
        };
    }

    private static void ApplyAvailableMetadata(CandidateFeatures features, TmdbDiscoverItem candidate, UserContext userContext, IReadOnlyDictionary<int, int>? watchedCollections, Context context, IReadOnlyList<string> genres, IReadOnlyList<string>? keywords)
    {
        if (features.HasRatingMetadata == true)
        {
            features.MarkExternalFeatureKnown(FeatureIndex.CombinedCriticScore);
        }

        if (candidate.HasPopularityMetadata)
        {
            features.MarkExternalFeatureKnown(FeatureIndex.PopularityScore);
        }

        if (candidate.KnownPeople is not null)
        {
            features.MarkExternalFeatureKnown(FeatureIndex.PeopleSimilarity);
        }

        if (candidate.HasCollectionMetadata)
        {
            features.FranchiseAffinity = SimilarityComputer.ComputeFranchiseAffinity(candidate.CollectionId, candidate.CollectionName, userContext.Franchises);
            features.MarkExternalFeatureKnown(FeatureIndex.FranchiseAffinity);
            if (watchedCollections is not null)
            {
                features.CollectionProgressionBoost = EngineConstants.ComputeCollectionProgressionBoost(watchedCollections.GetValueOrDefault(candidate.CollectionId));
                features.MarkExternalFeatureKnown(FeatureIndex.CollectionProgressionBoost);
            }
        }

        if (keywords is not null)
        {
            var keywordSet = new HashSet<string>(keywords, StringComparer.OrdinalIgnoreCase);
            features.TagSimilarity = SimilarityComputer.ComputeJaccardFromSets(keywordSet, userContext.Tags);
            features.MarkExternalFeatureKnown(FeatureIndex.TagSimilarity);
        }

        var producerMetadata = CurrentMetadata(candidate, context);
        features.HasProducerMetadata = false;
        if (ProducerEvidence.Keys(producerMetadata, MetadataBoundary(context), context.ReferenceTimeUtc) is { } producers)
        {
            features.StudioMatch = producers.Any(userContext.Studios.Contains);
            features.ProducerAffinity = userContext.ProducerPreferences.Affinity(producerMetadata, MetadataBoundary(context), genres, keywords, context.ReferenceTimeUtc);
            features.HasProducerMetadata = features.ProducerAffinity.HasValue;
            if (features.HasProducerMetadata == true)
            {
                features.MarkExternalFeatureKnown(FeatureIndex.StudioMatch);
            }
        }

        ApplySeriesLifecycle(features, candidate, context);

        if (ProductionCountries(candidate, context) is { } countries)
        {
            features.ProductionLocationAffinity = SimilarityComputer.ComputeProductionLocationAffinity(countries, userContext.Countries);
            features.MarkExternalFeatureKnown(FeatureIndex.ProductionLocationAffinity);
        }
    }

    private static void ApplySeriesLifecycle(CandidateFeatures features, TmdbDiscoverItem candidate, Context context)
    {
        if (features.IsSeries && ContentAffinityResolver.NormalizeSeriesLifecycle(CurrentMetadata(candidate, context)?.SeriesLifecycle) is { } status)
        {
            features.SeriesCompletability = EngineConstants.ComputeSeriesCompletability(true, status, hasEndDate: false);
            features.MarkExternalFeatureKnown(FeatureIndex.SeriesCompletability);
        }
    }

    internal static DateTime MetadataBoundary(Context context)
    {
        var boundary = context.MetadataObservedThroughUtc ?? context.ReferenceTimeUtc;
        if (context.MetadataCutoffUtc is { } cutoff && cutoff < boundary)
        {
            boundary = cutoff;
        }

        return context.User.CreditProfile?.CreditMetadataCutoffUtc is { } historical && historical < boundary ? historical : boundary;
    }

    internal static TitleMetadataSnapshot? CurrentMetadata(TmdbDiscoverItem candidate, Context context)
    {
        var supplied = candidate.TitleMetadata;
        if (supplied is not null && (supplied.TmdbId != candidate.Id || supplied.MediaType != candidate.MediaType))
        {
            return null;
        }

        var oldest = context.ReferenceTimeUtc.AddDays(-30);
        var boundary = MetadataBoundary(context);
        var cutoff = boundary < context.ReferenceTimeUtc ? boundary : context.ReferenceTimeUtc;
        var captured = context.MetadataAtReference is null ? supplied : context.MetadataAtReference.GetValueOrDefault((candidate.Id, candidate.MediaType));
        var allowed = captured?.At(cutoff, oldest);
        foreach (var observation in context.MetadataAcquisitions?.AsEnumerable() ?? Enumerable.Empty<TitleMetadataSnapshot>())
        {
            if (context.MetadataObservationScope is null || observation.ObservationScope != context.MetadataObservationScope
                || observation.Source != "seerr" || observation.TmdbId != candidate.Id || observation.MediaType != candidate.MediaType
                || observation.At(boundary, oldest) is not { } witnessed)
            {
                continue;
            }

            // Reconciliation creates detached projections with different field-time
            // maps. Admit the original witnessed fields, not equality with that cache projection.
            allowed = TitleMetadataMerger.WithSeerrObservation(witnessed, allowed, boundary, context.ReferenceTimeUtc);
        }

        return allowed;
    }

    private static string[]? ProductionCountries(TmdbDiscoverItem candidate, Context context)
    {
        var boundary = MetadataBoundary(context);
        var now = boundary < context.ReferenceTimeUtc ? boundary : context.ReferenceTimeUtc;
        var metadata = CurrentMetadata(candidate, context);
        var credits = candidate.Credits is { } captured && captured.TmdbId == candidate.Id && captured.MediaType == candidate.MediaType
            ? captured.At(now, context.ReferenceTimeUtc.AddDays(-30))
            : null;
        var values = metadata?.ProductionCountries ?? credits?.ProductionCountries;
        // Malformed/non-country tokens cannot establish a confirmed nonmatch.
        return values is { IsDefault: false } countries && countries.All(country => CountryIdentity.Canonical(country) is not null)
            ? CountryIdentity.Set(countries).ToArray()
            : null;
    }

    /// <summary>
    ///     Normalizes a raw TMDb popularity value into the [0, 1] range used by the PopularityScore feature.
    /// </summary>
    /// <param name="rawPopularity">The raw TMDb popularity value (typically 0-200+).</param>
    /// <returns>A normalized popularity score in [0, 1].</returns>
    internal static double NormalizePopularity(double rawPopularity)
    {
        if (!double.IsFinite(rawPopularity) || rawPopularity <= 0)
        {
            return 0.0;
        }

        return Math.Clamp(rawPopularity / PopularityNormalizationCap, 0.0, 1.0);
    }

    /// <summary>
    ///     Computes people similarity from a list of known people names against preferred people.
    /// </summary>
    /// <param name="knownPeople">The candidate's known people names.</param>
    /// <param name="preferredPeople">The user's preferred people set (case-insensitive).</param>
    /// <returns>A similarity score between 0.0 and 1.0.</returns>
    internal static double ComputePeopleSimilarityFromNames(
        IEnumerable<string>? knownPeople,
        HashSet<string> preferredPeople)
    {
        if (knownPeople == null || preferredPeople.Count == 0)
        {
            return 0.0;
        }

        var overlap = knownPeople
            .Where(p => !string.IsNullOrWhiteSpace(p) && preferredPeople.Contains(p))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();
        return Math.Clamp((double)overlap / Math.Min(preferredPeople.Count, MinPeopleForFullScore), 0.0, 1.0);
    }

    /// <summary>
    ///     Computes people similarity from TMDb discover data.
    /// </summary>
    private static double ComputePeopleSimilarity(
        TmdbDiscoverItem candidate,
        HashSet<string> preferredPeople)
    {
        if (preferredPeople.Count == 0 || candidate.KnownPeople is not { Count: > 0 })
        {
            return 0.0;
        }

        return ComputePeopleSimilarityFromNames(candidate.KnownPeople, preferredPeople);
    }

    private sealed record SupplierInputs(int[] GenreIds, string[]? Genres, string[]? Keywords);

    /// <summary>Prepared user metadata shared across all candidates in one scoring pass.</summary>
    /// <param name="Franchises">Stable and legacy franchise preference weights.</param>
    /// <param name="Tags">Own item/series tags, never folder-inherited tags.</param>
    /// <param name="Studios">Preferred production companies.</param>
    /// <param name="Engagement">Cached genre completion/rating inputs.</param>
    internal sealed record UserContext(Dictionary<string, double> Franchises, HashSet<string> Tags, HashSet<string> Studios, ContentScoring.GenreEngagementContext? Engagement)
    {
        /// <summary>Gets detached, title-balanced semantic evidence without guessing absent provider keywords.</summary>
        public ContentFitProfile ContentFit { get; init; } = ContentFitProfile.Empty;

        /// <summary>Gets current detached personal credits for identity-safe external affinity.</summary>
        public UserWatchProfile? CreditProfile { get; init; }

        /// <summary>Gets production-company evidence from this user's independent titles.</summary>
        public ProducerPreferenceProfile ProducerPreferences { get; init; } = ProducerPreferenceProfile.Empty;

        /// <summary>Gets or initializes a value indicating whether typed current history establishes actor/director preferences.</summary>
        public bool HasPeoplePreferences { get; init; }

        /// <summary>Gets or initializes a value indicating whether typed current history establishes writer preferences.</summary>
        public bool HasWriterPreferences { get; init; }

        /// <summary>Gets canonical production-country preferences, never language/origin guesses.</summary>
        public Dictionary<string, double> Countries { get; init; } = [];
    }

    /// <summary>Inputs shared between pre-scoring and final scoring; only genre-derived values change after alias updates.</summary>
    internal sealed record Context
    {
        /// <summary>Gets the captured UTC instant shared by every phase and replay of this scoring pass.</summary>
        public DateTime ReferenceTimeUtc { get; init; } = DateTime.UtcNow;

        /// <summary>Gets the bounded acquisition instant; absent proof retains the scoring-reference boundary.</summary>
        public DateTime? MetadataObservedThroughUtc { get; init; }

        /// <summary>Gets an authoritative historical cutoff, independent of both live clocks.</summary>
        public DateTime? MetadataCutoffUtc { get; init; }

        /// <summary>Gets the captured provider scope for witnessed same-pass observations.</summary>
        public string? MetadataObservationScope { get; init; }

        /// <summary>Gets immutable server-acquisition witnesses; cached timestamps cannot create these receipts.</summary>
        public IReadOnlySet<TitleMetadataSnapshot>? MetadataAcquisitions { get; init; }

        /// <summary>Gets the pass's detached initial metadata, before enrichment can replace or expire retained fields.</summary>
        public IReadOnlyDictionary<(int TmdbId, string MediaType), TitleMetadataSnapshot?>? MetadataAtReference { get; init; }

        /// <summary>Gets canonical personal genre weights.</summary>
        public required Dictionary<string, double> GenrePreferences { get; init; }

        /// <summary>Gets preferred people names.</summary>
        public required HashSet<string> PreferredPeople { get; init; }

        /// <summary>Gets the user's average watched year.</summary>
        public double AverageYear { get; init; }

        /// <summary>Gets the current genre exposure analysis.</summary>
        public required PreferenceBuilder.GenreExposureAnalysis GenreExposure { get; init; }

        /// <summary>Gets prepared personal metadata and engagement inputs.</summary>
        public required UserContext User { get; init; }

        /// <summary>Gets a value indicating whether scoring occurs on a weekend.</summary>
        public bool IsWeekend { get; init; }

        /// <summary>Gets optional model-specific feature means.</summary>
        public IReadOnlyList<double>? FeatureMeans { get; init; }

        /// <summary>Gets known distinct engaged title counts, or null when membership was unavailable.</summary>
        public IReadOnlyDictionary<int, int>? WatchedCollections { get; init; }
    }
}
