using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.Training;

/// <summary>
///     Builds training examples from discovery feedback (shown, dismissed, requested, watched).
/// </summary>
internal static class DiscoveryFeedbackExampleBuilder
{
    /// <summary>
    ///     Builds training examples from all discovery feedback entries.
    /// </summary>
    /// <param name="feedbackResults">All discovery feedback data (loaded from <see cref="IDiscoveryFeedbackStore"/>).</param>
    /// <param name="profileById">User watch profiles keyed by user ID (for computing user-specific features).</param>
    /// <param name="seriesEpisodeCounts">Per series episode count. Same weighting as inference. Null means neutral.</param>
    /// <param name="featureMeans">
    ///     Optional per-feature training-set means used to impute the features that cannot be computed for an
    ///     external candidate. Must be the SAME means discovery inference uses (see
    ///     <see cref="ExternalCandidateFeatureBuilder.ApplyMeanImputation" />) or discovery train/serve skew
    ///     returns. Null keeps the legacy neutral constants.
    /// </param>
    /// <param name="cancellationToken">Token to cancel the operation.</param>
    /// <param name="originalTagFrames">Original library tag inputs with their own user, item and frame times; absent legacy inputs remain undated.</param>
    /// <returns>A list of training examples and the count of discovery examples added.</returns>
    internal static (List<TrainingExample> Examples, int Count) BuildDiscoveryExamples(
        IReadOnlyList<DiscoveryFeedbackResult> feedbackResults,
        IReadOnlyDictionary<Guid, UserWatchProfile> profileById,
        IReadOnlyDictionary<Guid, int>? seriesEpisodeCounts,
        IReadOnlyList<double>? featureMeans,
        CancellationToken cancellationToken,
        IReadOnlyDictionary<Guid, (Guid ItemId, DateTime CapturedAtUtc, IReadOnlyList<string> Tags)[]>? originalTagFrames = null)
    {
        var examples = new List<TrainingExample>();
        var passiveTitlesByUser = new Dictionary<Guid, HashSet<Guid>>();

        if (feedbackResults.Count == 0)
        {
            return (examples, 0);
        }

        foreach (var userFeedback in feedbackResults)
        {
            cancellationToken.ThrowIfCancellationRequested();

            if (userFeedback.Entries.Count == 0)
            {
                continue;
            }

            profileById.TryGetValue(userFeedback.UserId, out var userProfile);
            if (!passiveTitlesByUser.TryGetValue(userFeedback.UserId, out var passiveTitles))
            {
                passiveTitles = [];
                passiveTitlesByUser[userFeedback.UserId] = passiveTitles;
            }

            var inputs = new FeedbackInputs(userFeedback.UserId, userProfile, seriesEpisodeCounts, featureMeans, originalTagFrames);
            AppendUserFeedbackExamples(examples, userFeedback, inputs, passiveTitles, cancellationToken);
        }

        var observed = examples.Where(example => example.IsObserved).Select(example => (example.UserId, example.ObservationId)).ToHashSet();
        examples.RemoveAll(example => example.IsPassiveSample && observed.Contains((example.UserId, example.ObservationId)));
        return (examples, examples.Count);
    }

    private static void AppendUserFeedbackExamples(
        List<TrainingExample> examples,
        DiscoveryFeedbackResult userFeedback,
        FeedbackInputs inputs,
        HashSet<Guid> passiveTitles,
        CancellationToken cancellationToken)
    {
        foreach (var entry in userFeedback.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var status = TrainingStatus(entry);
            if (IsCensored(entry, status))
            {
                continue;
            }

            var passive = status == DiscoveryInteractionStatus.Shown;
            var observation = TrainingExample.CreateProviderObservationId(userFeedback.UserId, entry.TmdbId, entry.MediaType);
            if (passive && (HasCurrentEngagement(entry, inputs.Profile) || passiveTitles.Count >= EngineConstants.DiscoveryMaximumPassiveSamplesPerUser || !passiveTitles.Add(observation)))
            {
                continue;
            }

            var features = BuildFeedbackFeatures(entry, inputs, out var hasLegacyPopularity);
            examples.Add(new TrainingExample
            {
                Features = features,
                Label = GetLabelForStatus(status),
                GeneratedAtUtc = GetLatestInteractionUtc(entry),
                PredictionAtUtc = entry.ShownAtUtc,
                OutcomeAtUtc = passive ? null : GetLatestInteractionUtc(entry),
                CompletionProofVersion = status == DiscoveryInteractionStatus.RequestedAndWatched ? 1 : 0,
                CompletionEpoch = status == DiscoveryInteractionStatus.RequestedAndWatched ? entry.CompletionEpoch : null,
                PredictionOrigin = entry.HasConfirmedPrediction ? entry.PredictionOrigin ?? PredictionOrigin.Unknown : PredictionOrigin.Unknown,
                SampleWeight = FeedbackSampleWeight(passive, hasLegacyPopularity),
                UserId = userFeedback.UserId,
                ObservationId = observation,
                HasStableObservationId = true,
                IsObserved = !passive,
                IsPassiveSample = passive
            });
        }
    }

    private static bool IsCensored(DiscoveryFeedbackEntry entry, DiscoveryInteractionStatus status)
        => entry.PredictionInputsCompacted || status == DiscoveryInteractionStatus.Generated
            || (status == DiscoveryInteractionStatus.Shown && entry.ImpressionAtUtc.HasValue
                && (DateTime.UtcNow - entry.ImpressionAtUtc.Value).TotalDays < EngineConstants.RecommendationInfluenceWindowDays);

    private static bool HasCurrentEngagement(DiscoveryFeedbackEntry entry, UserWatchProfile? profile)
        => profile?.WatchedItems.Any(row => row.HasMeaningfulInteraction() && MatchesTitle(entry, row)) == true;

    private static bool MatchesTitle(DiscoveryFeedbackEntry entry, WatchedItemInfo row)
    {
        if (!string.Equals(entry.MediaType?.Trim(), "tv", StringComparison.OrdinalIgnoreCase))
        {
            return string.Equals(row.ItemType, "Movie", StringComparison.OrdinalIgnoreCase) && row.TmdbId == entry.TmdbId;
        }

        if (row.SeriesId.GetValueOrDefault() != Guid.Empty)
        {
            return row.SeriesTmdbId == entry.TmdbId;
        }

        return string.Equals(row.ItemType, "Series", StringComparison.OrdinalIgnoreCase) && row.TmdbId == entry.TmdbId;
    }

    private static double FeedbackSampleWeight(bool passive, bool legacyPopularity)
    {
        if (passive)
        {
            return EngineConstants.DiscoveryPassiveSampleWeight;
        }

        return legacyPopularity ? EngineConstants.DiscoveryFeedbackSampleWeight * 0.5 : EngineConstants.DiscoveryFeedbackSampleWeight;
    }

    private static CandidateFeatures BuildFeedbackFeatures(
        DiscoveryFeedbackEntry entry,
        FeedbackInputs inputs,
        out bool hasLegacyPopularity)
    {
        hasLegacyPopularity = entry.HasPopularityMetadata is null && entry.Popularity <= 0;
        // Current captures already have the fitting contract. Supported older captures
        // need newly derived inputs from their original evidence, not a version stamp
        // on legacy coordinates. Unsupported captures stay unchanged and ineligible.
        if (entry.HasConfirmedPrediction && entry.ScoringFeatures is { } captured
            && captured.FeatureDerivationVersion is not (>= 0 and < CandidateFeatures.CurrentFeatureDerivationVersion))
        {
            return captured.Copy();
        }

        var cutoff = DateTimeNormalization.ToUtc(entry.ShownAtUtc);
        var featureProfile = inputs.Profile is not null ? TrainingHistory.Before(inputs.Profile, cutoff) : null;
        if (featureProfile is not null)
        {
            var captures = TrainingHistory.OriginalTagCaptures(inputs.OriginalTagFrames, inputs.UserId, cutoff);
            if (captures.Count > 0)
            {
                featureProfile = TrainingHistory.BeforePlaybackSnapshot(featureProfile, cutoff, recordedTags: captures);
            }
        }

        BuildUserContext(featureProfile, inputs.SeriesEpisodeCounts, out var genres, out var avgYear, out var people, out var exposure);
        var entryGenres = entry.Genres ?? Array.Empty<string>();
        var (familiarity, completion, abandonment) = featureProfile is not null
            ? ContentScoring.ComputeGenreEngagement(entryGenres, featureProfile)
            : (0.0, 0.5, 0.0);
        var features = BuildFeaturesFromEntry(entry, genres, people, avgYear, exposure, inputs.FeatureMeans, out hasLegacyPopularity);
        features.HasUserInteraction = familiarity > 0.0;
        features.CompletionRatio = completion;
        features.IsAbandoned = abandonment;
        features.UserRatingScore = featureProfile is not null ? ContentScoring.ComputeGenreRatingScore(entryGenres, featureProfile) : 0.5;
        ApplyLegacyMetadata(features, entry, featureProfile, entryGenres);
        ExternalCandidateFeatureBuilder.ApplyMeanImputation(features, inputs.FeatureMeans);
        return features;
    }

    private static void ApplyLegacyMetadata(CandidateFeatures features, DiscoveryFeedbackEntry entry, UserWatchProfile? featureProfile, IReadOnlyList<string> entryGenres)
    {
        var cutoff = DateTimeNormalization.ToUtc(entry.ShownAtUtc);
        var metadata = entry.TitleMetadata is { } original && original.TmdbId == entry.TmdbId && original.MediaType == entry.MediaType
            ? original.At(cutoff)
            : null;
        if (metadata?.Keywords is { } keywords)
        {
            var tags = featureProfile is null
                ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
                : PreferenceBuilder.BuildMetadataPreferenceSet(featureProfile, _ => null, row => (row.Tags, row.OwnTags, row.SeriesTags));
            features.TagSimilarity = SimilarityComputer.ComputeJaccardFromSets(new HashSet<string>(keywords, StringComparer.OrdinalIgnoreCase), tags);
            features.MarkExternalFeatureKnown(FeatureIndex.TagSimilarity);
        }

        ApplyLegacyCredits(features, entry, featureProfile, entryGenres, metadata, cutoff);

        // A legacy KnownPeople list already distinguishes observed empty from
        // missing. Do not erase that evidence merely because typed IDs were absent.
        if (entry.KnownPeople is { Count: 0 } && features.PeopleSimilarity <= 0)
        {
            features.PersonGenreAffinity = 0;
            features.HasPersonGenreMetadata = true;
            features.MarkExternalFeatureKnown(FeatureIndex.PeopleGenreInteraction);
        }

        if (metadata?.ProductionCompanies is not null)
        {
            var producers = featureProfile is null ? ProducerPreferenceProfile.Empty : ProducerPreferenceProfile.Create(featureProfile, null, cutoff);
            features.ProducerAffinity = producers.Affinity(metadata, cutoff, entryGenres, metadata.Keywords);
            features.StudioMatch = features.ProducerAffinity is > 0;
            if (features.ProducerAffinity.HasValue)
            {
                features.MarkExternalFeatureKnown(FeatureIndex.StudioMatch);
            }
        }

        features.HasProducerMetadata = features.ProducerAffinity.HasValue;
    }

    private static void ApplyLegacyCredits(CandidateFeatures features, DiscoveryFeedbackEntry entry, UserWatchProfile? featureProfile, IReadOnlyList<string> entryGenres, TitleMetadataSnapshot? metadata, DateTime cutoff)
    {
        var credits = entry.ScoringFeatures?.Credits?.At(cutoff);
        if (credits is null)
        {
            return;
        }

        var observedNames = features.IsExternalFeatureKnown(FeatureIndex.PeopleSimilarity);
        var nameSimilarity = features.PeopleSimilarity;
        var creditProfile = featureProfile ?? new UserWatchProfile { CreditMetadataCutoffUtc = cutoff };
        CreditPreferenceProfile.Create(creditProfile, new Dictionary<Guid, CreditMetadataSnapshot> { [Guid.Empty] = credits }, cutoff)
            .Apply(features, credits, entryGenres, metadata, metadata?.Keywords);
        if (observedNames && credits.Cast is null && features.HasPeopleMetadata == false)
        {
            // Missing historical cast cannot withdraw the original observed
            // names. Available cast or a real typed director match still wins.
            features.PeopleSimilarity = nameSimilarity;
            features.HasPeopleMetadata = true;
            features.MarkExternalFeatureKnown(FeatureIndex.PeopleSimilarity);
        }
    }

    /// <summary>
    ///     Builds the per-user preference context (genre preferences, average year, preferred people, genre-exposure analysis) for discovery-feedback feature computation.
    /// </summary>
    /// <param name="userProfile">The user's watch profile, or <c>null</c>.</param>
    /// <param name="seriesEpisodeCounts">Optional per-series episode-count map.</param>
    /// <param name="genrePreferences">Receives the genre preference vector.</param>
    /// <param name="avgYear">Receives the user's average watched production year.</param>
    /// <param name="preferredPeople">Receives the preferred-people set.</param>
    /// <param name="genreExposure">Receives the genre-exposure analysis.</param>
    private static void BuildUserContext(
        UserWatchProfile? userProfile,
        IReadOnlyDictionary<Guid, int>? seriesEpisodeCounts,
        out Dictionary<string, double> genrePreferences,
        out double avgYear,
        out HashSet<string> preferredPeople,
        out PreferenceBuilder.GenreExposureAnalysis genreExposure)
    {
        genrePreferences = userProfile != null
            ? PreferenceBuilder.BuildGenrePreferenceVector(userProfile, seriesEpisodeCounts)
            : new Dictionary<string, double>();

        avgYear = userProfile != null
            ? ContentScoring.ComputeAverageYear(userProfile)
            : 0.0;

        preferredPeople = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (userProfile?.TopPeople is { } topPeople)
        {
            foreach (var person in topPeople)
            {
                preferredPeople.Add(person);
            }
        }

        genreExposure = userProfile != null
            ? PreferenceBuilder.BuildGenreExposureAnalysis(genrePreferences, userProfile)
            : new PreferenceBuilder.GenreExposureAnalysis
            {
                UnderexposedGenres = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                DominantGenres = new HashSet<string>(StringComparer.OrdinalIgnoreCase),
                AveragePreferenceWeight = 0,
                GenrePreferences = genrePreferences,
                Confidence = 0.0,
                IsValid = false
            };
    }

    /// <summary>
    ///     Maps a <see cref="DiscoveryInteractionStatus"/> to the appropriate training label.
    /// </summary>
    private static double GetLabelForStatus(DiscoveryInteractionStatus status)
    {
        return status switch
        {
            DiscoveryInteractionStatus.RequestedAndWatched => EngineConstants.DiscoveryRequestedAndWatchedLabel,
            DiscoveryInteractionStatus.Requested => EngineConstants.DiscoveryRequestedLabel,
            DiscoveryInteractionStatus.Dismissed => EngineConstants.DiscoveryDismissedLabel,
            DiscoveryInteractionStatus.Shown => EngineConstants.DiscoveryShownLabel,
            _ => EngineConstants.DiscoveryShownLabel
        };
    }

    /// <summary>
    ///     Ages the classified outcome from its own action, never from later passive visibility or publication.
    /// </summary>
    private static DateTime GetLatestInteractionUtc(DiscoveryFeedbackEntry entry)
        => TrainingStatus(entry) switch
        {
            DiscoveryInteractionStatus.RequestedAndWatched => entry.ConfirmedPlaybackAtUtc!.Value,
            DiscoveryInteractionStatus.Requested => entry.RequestedAtUtc.GetValueOrDefault(entry.ShownAtUtc),
            DiscoveryInteractionStatus.Dismissed => entry.DismissedAtUtc.GetValueOrDefault(entry.ShownAtUtc),
            DiscoveryInteractionStatus.Shown => entry.ImpressionAtUtc.GetValueOrDefault(entry.ShownAtUtc),
            _ => entry.ShownAtUtc
        };

    private static DiscoveryInteractionStatus TrainingStatus(DiscoveryFeedbackEntry entry)
        => entry.GetStatus() == DiscoveryInteractionStatus.RequestedAndWatched && !entry.HasCertifiedPostRequestPlayback
            ? DiscoveryInteractionStatus.Requested
            : entry.GetStatus();

    /// <summary>
    ///     Builds a CandidateFeatures vector from a discovery feedback entry.
    /// </summary>
    private static CandidateFeatures BuildFeaturesFromEntry(
        DiscoveryFeedbackEntry entry,
        Dictionary<string, double> genrePreferences,
        HashSet<string> preferredPeople,
        double avgYear,
        PreferenceBuilder.GenreExposureAnalysis genreExposure,
        IReadOnlyList<double>? featureMeans,
        out bool hasLegacyPopularity)
    {
        var genres = entry.Genres ?? Array.Empty<string>();
        var genreSet = GenreNormalizer.Set(genres);

        var genreSimilarity = SimilarityComputer.ComputeGenreSimilarity(genres, genrePreferences);

        var hasRating = entry.HasRatingMetadata ?? (double.IsFinite(entry.TmdbRating) && entry.TmdbRating > 0);
        var hasPopularity = entry.HasPopularityMetadata ?? (double.IsFinite(entry.Popularity) && entry.Popularity > 0);
        var combinedCriticScore = ContentScoring.ComputeCombinedCriticScore(hasRating ? (float?)entry.TmdbRating : null, null);

        // Unrecorded legacy feedback retained a year, not the original release date.
        var recencyScore = .5;

        var yearProximityScore = ContentScoring.ComputeYearProximity(entry.Year, avgYear);

        var peopleSimilarity = 0.0;
        if (entry.KnownPeople is { Count: > 0 } && preferredPeople.Count > 0)
        {
            peopleSimilarity = ExternalCandidateFeatureBuilder.ComputePeopleSimilarityFromNames(
                entry.KnownPeople, preferredPeople);
        }

        var popularityScore = ExternalCandidateFeatureBuilder.NormalizePopularity(entry.Popularity);
        hasLegacyPopularity = entry.HasPopularityMetadata is null && entry.Popularity <= 0;

        var isSeries = string.Equals(entry.MediaType, "tv", StringComparison.OrdinalIgnoreCase);

        var features = new CandidateFeatures
        {
            FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion,
            HasPersonGenreMetadata = false,
            HasWriterGenreMetadata = false,
            IsExternalCandidate = true,
            HasGenreEvidence = genreSet.Count > 0 && genrePreferences.Count > 0,
            GenreSimilarity = genreSimilarity,
            CombinedCriticScore = combinedCriticScore,
            HasRatingMetadata = hasRating,
            RecencyScore = recencyScore,
            HasRecencyMetadata = false,
            HasLibraryAddedMetadata = false,
            HasYearMetadata = entry.Year is >= 1 and <= 9999,
            YearProximityScore = yearProximityScore,
            GenreCount = genreSet.Count,
            IsSeries = isSeries,
            PeopleSimilarity = peopleSimilarity,
            HasPeopleMetadata = entry.KnownPeople is not null,
            PopularityScore = popularityScore,
            HasPopularityMetadata = hasPopularity,

            CollaborativeScore = 0.5,
            StudioMatch = false,
            SeriesProgressionBoost = 0.0,
            DayOfWeekAffinity = 0.5,
            HourOfDayAffinity = 0.5,
            IsWeekend = entry.ShownAtUtc.DayOfWeek is DayOfWeek.Saturday or DayOfWeek.Sunday,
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

        // Genre exposure features
        var (underexposure, dominanceRatio, affinityGap) =
            PreferenceBuilder.ComputeGenreExposureFeatures(genres, genreExposure);
        features.GenreUnderexposure = underexposure;
        features.GenreDominanceRatio = dominanceRatio;
        features.GenreAffinityGap = affinityGap;

        // Preserve observed fields; each model imputes only its own vector copy.
        if (entry.KnownPeople is not null)
        {
            features.MarkExternalFeatureKnown(FeatureIndex.PeopleSimilarity);
        }

        if (hasRating)
        {
            features.MarkExternalFeatureKnown(FeatureIndex.CombinedCriticScore);
        }

        if (hasPopularity)
        {
            features.MarkExternalFeatureKnown(FeatureIndex.PopularityScore);
        }

        ExternalCandidateFeatureBuilder.ApplyMeanImputation(features, featureMeans);

        return features;
    }

    private sealed record FeedbackInputs(
        Guid UserId,
        UserWatchProfile? Profile,
        IReadOnlyDictionary<Guid, int>? SeriesEpisodeCounts,
        IReadOnlyList<double>? FeatureMeans,
        IReadOnlyDictionary<Guid, (Guid ItemId, DateTime CapturedAtUtc, IReadOnlyList<string> Tags)[]>? OriginalTagFrames);
}
