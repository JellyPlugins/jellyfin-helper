using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.Training;

/// <summary>
///     Static helper methods for computing features from cached recommendation data during training.
/// </summary>
internal static class TrainingFeatureComputer
{
    /// <summary>
    ///     Builds a set of preferred studio names for a user from a precomputed item-to-studios lookup.
    /// </summary>
    /// <param name="userProfile">The user's watch profile.</param>
    /// <param name="itemStudiosLookup">Precomputed itemId ? studios mapping built once from all previous results.</param>
    /// <param name="producerMetadata">Qualified producer snapshots; unqualified lookup labels are retained only for compatibility.</param>
    /// <param name="producerAtUtc">The prediction-time producer acquisition cutoff.</param>
    /// <returns>Set of preferred studio names.</returns>
    internal static HashSet<string> BuildStudioPreferenceSetFromCache(
        UserWatchProfile userProfile,
        Dictionary<Guid, IReadOnlyList<string>> itemStudiosLookup,
        IReadOnlyDictionary<Guid, TitleMetadataSnapshot?>? producerMetadata = null,
        DateTime? producerAtUtc = null)
        => ProducerEvidence.Preferences(userProfile, producerMetadata, producerAtUtc);

    /// <summary>
    ///     Builds a set of preferred tag names for a user from a precomputed item-to-tags lookup.
    /// </summary>
    /// <param name="userProfile">The user's watch profile.</param>
    /// <param name="itemTagsLookup">Precomputed itemId ? tags mapping built once from all previous results.</param>
    /// <returns>Set of preferred tag names.</returns>
    internal static HashSet<string> BuildTagPreferenceSetFromCache(
        UserWatchProfile userProfile,
        Dictionary<Guid, IReadOnlyList<string>> itemTagsLookup)
        => PreferenceBuilder.BuildMetadataPreferenceSet(
            userProfile,
            itemTagsLookup.GetValueOrDefault,
            row => (row.Tags, row.OwnTags, row.SeriesTags));

    /// <summary>
    ///     Computes temporal affinity for training examples using the actual watch timestamp.
    /// </summary>
    /// <param name="watchedItem">The watched item (may be null for unmatched items).</param>
    /// <param name="candidateGenres">The candidate item's genres.</param>
    /// <param name="userProfile">The user's watch profile.</param>
    /// <param name="isDay">True for day-of-week affinity, false for hour-of-day affinity.</param>
    /// <param name="predictionTimeUtc">Optional exact prediction clock shared with the other reconstructed signals.</param>
    /// <returns>A temporal affinity score between 0 and 1, or 0.5 if no timestamp is available.</returns>
    internal static double ComputeTrainingTemporalAffinity(
        WatchedItemInfo? watchedItem,
        IReadOnlyList<string>? candidateGenres,
        UserWatchProfile userProfile,
        bool isDay,
        DateTime? predictionTimeUtc = null)
    {
        if (watchedItem?.LastPlayedDate is null || candidateGenres is null || candidateGenres.Count == 0)
        {
            return 0.5;
        }

        var candidateGenreSet = GenreNormalizer.Set(candidateGenres);
        return ComputeTrainingTemporalAffinity(watchedItem, candidateGenreSet, userProfile, isDay, predictionTimeUtc);
    }

    /// <summary>
    ///     Core implementation that takes a prebuilt genre set.
    /// </summary>
    /// <param name="watchedItem">Watched item that provides the reference timestamp.</param>
    /// <param name="candidateGenreSet">Genre set of the candidate.</param>
    /// <param name="userProfile">User profile to scan for bucket history.</param>
    /// <param name="isDay">True for day of week affinity, false for hour bucket.</param>
    /// <param name="predictionTimeUtc">Optional exact prediction clock.</param>
    /// <returns>Temporal affinity between 0 and 1, or 0.5 when insufficient data exists.</returns>
    internal static double ComputeTrainingTemporalAffinity(
        WatchedItemInfo? watchedItem,
        HashSet<string> candidateGenreSet,
        UserWatchProfile userProfile,
        bool isDay,
        DateTime? predictionTimeUtc = null)
    {
        if (watchedItem?.LastPlayedDate is null || candidateGenreSet.Count == 0 || userProfile.WatchedItems.Count < 10)
        {
            return 0.5;
        }

        var reference = DateTimeNormalization.ToUtc(predictionTimeUtc ?? watchedItem.LastPlayedDate.Value);
        var excludedSeries = watchedItem.SeriesId ?? (string.Equals(watchedItem.ItemType, "Series", StringComparison.OrdinalIgnoreCase) ? watchedItem.ItemId : (Guid?)null);
        return TemporalFeatures.ComputeTemporalAffinity(candidateGenreSet, userProfile, reference, isDay, watchedItem.ItemId, excludedSeries);
    }

    /// <summary>
    ///     Builds a single aggregated TrainingExample from all episodes of a series.
    /// </summary>
    /// <param name="examples">Collection that receives the generated example.</param>
    /// <param name="episodes">Episodes belonging to the series.</param>
    /// <param name="seriesId">Series identifier.</param>
    /// <param name="userProfile">Watch profile for the user being trained.</param>
    /// <param name="inputs">Historical numerical, preference and metadata inputs from the same self-excluded boundary.</param>
    internal static void AddAggregatedSeriesExample(
        List<TrainingExample> examples,
        List<WatchedItemInfo> episodes,
        Guid seriesId,
        UserWatchProfile userProfile,
        SeriesFeatureInputs inputs)
    {
        var genrePreferences = inputs.GenrePreferences;
        var coOccurrence = inputs.CoOccurrence;
        var collaborativeMax = inputs.CollaborativeMax;
        var avgYear = inputs.AvgYear;
        var genreExposure = inputs.GenreExposure;
        var cachedPeopleLookup = inputs.CachedPeopleLookup;
        var preferredPeopleWeights = inputs.PreferredPeopleWeights;
        var preferredStudios = inputs.PreferredStudios;
        var itemTagsLookup = inputs.ItemTagsLookup;
        var preferredTags = inputs.PreferredTags;
        var preferredFranchises = inputs.PreferredFranchises;
        var preferredCountries = inputs.PreferredCountries;
        var preferredInheritedTags = inputs.PreferredInheritedTags;
        var preferredWriterWeights = inputs.PreferredWriterWeights;
        var genreStudioIdf = inputs.GenreStudioIdf;
        var organicFallbackTimestamp = inputs.OrganicFallbackTimestamp;
        var seriesAffinityContext = inputs.SeriesAffinityContext;
        var parentSeriesRating = inputs.ParentSeriesRating;
        var seriesTmdbId = inputs.SeriesTmdbId;
        var collectionProgressionBoost = inputs.CollectionProgressionBoost;
        var seriesMetadata = inputs.SeriesMetadata;
        var preparedContentFit = seriesMetadata?.ContentFit;
        var producerMetadata = seriesMetadata?.ProducerMetadata;
        var preparedCredits = seriesMetadata?.Credits;
        var preparedProducers = seriesMetadata?.ProducerPreferences;
        var candidateCredits = seriesMetadata?.CandidateCredits;
        // Use latest episode for temporal signals.
        var mostRecent = episodes
            .OrderByDescending(e => e.LastPlayedDate)
            .FirstOrDefault();
        var outcomeAt = SeriesOutcomeAtUtc(episodes, parentSeriesRating);
        var predictionTime = DateTimeNormalization.ToUtc(mostRecent?.LastPlayedDate ?? outcomeAt ?? organicFallbackTimestamp);
        var capturedTags = CapturedSeriesTags(seriesMetadata, predictionTime);
        episodes = episodes.Select(episode => episode.AtMetadataCutoff(predictionTime)).ToList();
        mostRecent = mostRecent?.AtMetadataCutoff(predictionTime);

        var playedEps = episodes.Count(e => e.Played);
        var completionRatio = ComputeSeriesCompletionRatio(episodes);

        var collabScore = ContentScoring.ComputeCollaborativeScore(seriesId, coOccurrence, collaborativeMax);

        var peopleSimilarity = cachedPeopleLookup.TryGetValue(seriesId, out var seriesPeople)
            ? SimilarityComputer.ComputePeopleSimilarity(seriesPeople, preferredPeopleWeights)
            : 0.0;

        // StudioMatch and TagSimilarity: look up by seriesId
        var studioMatch = false;
        var tagSimilarity = 0.0;

        var producerSnapshot = producerMetadata is not null && producerMetadata.TryGetValue(seriesId, out var capturedProducer) ? capturedProducer : mostRecent?.TitleMetadata;
        var producerKeys = ProducerEvidence.Keys(producerSnapshot, predictionTime);
        if (producerKeys is { Count: > 0 } seriesStudios)
        {
            studioMatch = seriesStudios.Any(preferredStudios.Contains);
        }

        var seriesTags = capturedTags;
        if (seriesTags is { Count: > 0 })
        {
            tagSimilarity = ComputeTagSimilarityFromCache(seriesTags, preferredTags);
        }

        var allGenres = AggregateSeriesGenres(episodes, out _);

        var genreList = allGenres.ToList();
        AggregateSeriesContentFields(
            episodes,
            out var seriesFranchise,
            out var seriesCountries,
            out var seriesInheritedTags,
            out var seriesWriters);

        // Exclude the series id and every watched record of this series from genre engagement to prevent
        // label leakage. Derived from the full profile, not the episodes parameter, because engagement
        // scans the whole profile: an episode of this series that is absent from the passed-in list
        // (a filtered subset) would otherwise leak its own label back into the aggregate.
        var episodeIds = ContentScoring.BuildSeriesExcludeSet(seriesId, userProfile);
        var languageProfile = preparedContentFit is null || preparedCredits is null || preparedProducers is null
            ? TrainingHistory.Before(userProfile, predictionTime, episodeIds)
            : userProfile;
        var credits = preparedCredits ?? CreditPreferenceProfile.Create(languageProfile, referenceTimeUtc: predictionTime);
        candidateCredits = (candidateCredits ?? mostRecent?.SeriesCredits)?.At(predictionTime);
        // Shared lookup tags may be today's library values. Only the captured
        // own/parent tags can supply the candidate's historical context.
        var (familiarity3, genreAvgCompletion3, genreAbandonRate3) = ContentScoring.ComputeGenreEngagement(genreList, userProfile, episodeIds);
        var userRatingScore3 = ContentScoring.ComputeGenreRatingScore(genreList, userProfile, episodeIds);

        // SeriesAffinity on the same basis as inference, excluding this series from the progressing-series
        // comparison so an aggregated example is not scored for affinity to itself (self-leakage).
        var seriesAffinity = seriesAffinityContext is not null
            ? ContentScoring.ComputeSeriesAffinity(true, seriesId, genreList, seriesAffinityContext, cachedPeopleLookup, excludeSeriesId: seriesId)
            : 0.0;

        var features = new CandidateFeatures
        {
            FeatureDerivationVersion = CandidateFeatures.CurrentFeatureDerivationVersion,
            GenreSimilarity = SimilarityComputer.ComputeGenreSimilarity(genreList, genrePreferences),
            HasGenreEvidence = genreList.Count > 0 && genrePreferences.Count > 0,
            CollaborativeScore = collabScore,
            GenreCount = genreList.Count,
            IsSeries = true,
            UserRatingScore = userRatingScore3,
            HasUserInteraction = familiarity3 > 0.0,
            CompletionRatio = genreAvgCompletion3,
            IsAbandoned = genreAbandonRate3,
            PeopleSimilarity = peopleSimilarity,
            StudioMatch = studioMatch,
            ProducerAffinity = (preparedProducers ?? ProducerPreferenceProfile.Create(languageProfile, producerMetadata, predictionTime)).Affinity(producerSnapshot, predictionTime, genreList, capturedTags),
            SeriesAffinity = seriesAffinity,
            DayOfWeekAffinity = ComputeTrainingTemporalAffinity(mostRecent, allGenres, userProfile, isDay: true, predictionTimeUtc: predictionTime),
            HourOfDayAffinity = ComputeTrainingTemporalAffinity(mostRecent, allGenres, userProfile, isDay: false, predictionTimeUtc: predictionTime),
            IsWeekend = TemporalFeatures.ResolveIsWeekend(userProfile, mostRecent?.LastPlayedDate ?? organicFallbackTimestamp),
            TagSimilarity = tagSimilarity,
            LanguageAffinity = ComputeLanguageAffinityFromCache(mostRecent?.AudioLanguages ?? [], languageProfile),
            HasAudioLanguageEvidence = HasLanguageEvidence(mostRecent?.AudioLanguages, languageProfile.LanguageProfile, mostRecent?.HasAudioLanguageMetadata),
            SubtitleLanguageAffinity = ComputeSubtitleLanguageAffinityFromCache(mostRecent?.SubtitleLanguages ?? [], languageProfile),
            HasSubtitleLanguageEvidence = HasLanguageEvidence(mostRecent?.SubtitleLanguages, languageProfile.SubtitleLanguageProfile, mostRecent?.HasSubtitleLanguageMetadata),
            CollectionProgressionBoost = collectionProgressionBoost,
            FranchiseAffinity = SimilarityComputer.ComputeFranchiseAffinity(episodes.Select(episode => episode.TmdbCollectionId).FirstOrDefault(id => id > 0), seriesFranchise, preferredFranchises),
            ProductionLocationAffinity = SimilarityComputer.ComputeProductionLocationAffinity([.. seriesCountries], preferredCountries),
            InheritedTagSimilarity = SimilarityComputer.ComputeInheritedTagSimilarity([.. seriesInheritedTags], preferredInheritedTags),
            SeriesCompletability = ComputeSeriesCompletability(mostRecent, predictionTime),
            WriterAffinity = SimilarityComputer.ComputeWriterAffinity([.. seriesWriters], preferredWriterWeights),
            // Use the representative episode's billed cast for the series, mirroring how the other training
            // paths and inference derive BillingWeightedPeople from the candidate's own billing. Leaving it
            // at 0 trained the model to ignore a signal that is present at serve time for series candidates.
            BillingWeightedPeople = SimilarityComputer.ComputeBillingWeightedPeople(
                BuildBillingMapFromCache(
                    mostRecent?.PeopleNames ?? [],
                    mostRecent?.PeopleWeights ?? []),
                preferredPeopleWeights),
            GenreStudioIdfPrior = SimilarityComputer.ComputeGenreStudioIdfPrior(genreList, producerKeys, genreStudioIdf)
        };

        ApplyNumericMetadata(features, mostRecent?.ScoringMetadata, predictionTime, avgYear);

        // Genre exposure features
        var (underexp, domRatio, affGap) =
            PreferenceBuilder.ComputeGenreExposureFeatures(genreList, genreExposure);
        features.GenreUnderexposure = underexp;
        features.GenreDominanceRatio = domRatio;
        features.GenreAffinityGap = affGap;
        features.HasProducerMetadata = features.ProducerAffinity.HasValue;
        credits.Apply(features, candidateCredits, genreList, producerSnapshot, capturedTags);
        var neighbors = seriesMetadata?.Neighbors ?? BuildNeighborInputs(languageProfile, credits, producerMetadata, predictionTime);
        features.ContentNearestNeighborScore = ComputeContentNearestNeighborFromCache(
            genreList, credits.Keys(candidateCredits).ToArray(), producerKeys ?? [], neighbors.Genres, neighbors.People, neighbors.Studios);

        var contentFit = preparedContentFit ?? ContentFitProfile.Create(languageProfile, itemTagsLookup.GetValueOrDefault, episodeIds, metadataCutoff: predictionTime, referenceTimeUtc: predictionTime);
        var metadataAtPrediction = mostRecent?.TitleMetadata?.At(predictionTime);
        contentFit.Apply(features, genreList, capturedTags, mostRecent?.OfficialRating, genrePreferences, metadataAtPrediction);

        // Label from aggregated completion.
        var (label, isObserved) = ComputeAggregatedSeriesOutcome(episodes, parentSeriesRating, playedEps, completionRatio);

        examples.Add(
            new TrainingExample
            {
                Features = features,
                Label = label,
                GeneratedAtUtc = predictionTime,
                PredictionAtUtc = predictionTime,
                OutcomeAtUtc = outcomeAt,
                HasUnknownOutcomeAge = isObserved && !outcomeAt.HasValue,
                CompletionProofVersion = outcomeAt.HasValue ? 1 : 0,
                CompletionEpoch = outcomeAt.HasValue ? episodes.Select(episode => episode.ConfirmedCompletion?.Epoch).FirstOrDefault(epoch => epoch.HasValue) : null,
                PredictionOrigin = PredictionOrigin.Library,
                SampleWeight = 0.7,
                UserId = userProfile.UserId,
                ObservationId = TrainingExample.CreateTitleObservationId(userProfile.UserId, seriesId, seriesTmdbId, isSeries: true),
                ObservationAliases = [TrainingExample.CreateLibraryObservationId(userProfile.UserId, seriesId)],
                HasStableObservationId = true,
                IsObserved = isObserved
            });
    }

    private static IReadOnlyList<string> CapturedSeriesTags(SeriesMetadata? metadata, DateTime predictionTime)
    {
        if (metadata?.CandidateTagCapture is { } captured && captured.CapturedAtUtc.Kind == DateTimeKind.Utc
            && captured.CapturedAtUtc > DateTime.UnixEpoch && captured.CapturedAtUtc <= predictionTime && captured.Tags is not null)
        {
            return captured.Tags;
        }

        return [];
    }

    private static double ComputeSeriesCompletionRatio(List<WatchedItemInfo> episodes)
        => episodes.Count > 0
            ? Math.Clamp(episodes.Average(ContentScoring.ComputeCompletionRatio), 0.0, 1.0)
            : 0.0;

    /// <summary>Derives the series label and observation status from current outcomes, never historical features.</summary>
    /// <param name="episodes">Current episode outcomes.</param>
    /// <param name="parentSeriesRating">Current explicit parent-series rating.</param>
    /// <param name="playedEpisodes">Number of played episodes.</param>
    /// <param name="completionRatio">Aggregated completion ratio.</param>
    /// <returns>The label and whether any independent outcome was observed.</returns>
    private static (double Label, bool IsObserved) ComputeAggregatedSeriesOutcome(
        List<WatchedItemInfo> episodes, double? parentSeriesRating, int playedEpisodes, double completionRatio)
    {
        var parentRating = NormalizeExplicitRating(parentSeriesRating);
        var label = parentRating ?? AverageExplicitRatings(episodes) ?? playedEpisodes switch
        {
            0 when episodes.Any(e => e.IsFavorite) => 0.65,
            _ => ContentScoring.ComputeEngagementLabel(completionRatio)
        };
        var isObserved = parentRating.HasValue || episodes.Any(e => e.Played || e.IsFavorite || (e.UserRating is > 0 && double.IsFinite(e.UserRating.Value)));
        return (label, isObserved);
    }

    /// <summary>Normalizes a finite positive explicit rating; absent, invalid and unrated values retain the episode-label fallback.</summary>
    /// <param name="rating">The current explicit outcome rating on a ten-point scale.</param>
    /// <returns>The clamped normalized rating, or null when no valid rating exists.</returns>
    private static double? NormalizeExplicitRating(double? rating)
    {
        if (rating is not { } value || value <= 0 || !double.IsFinite(value))
        {
            return null;
        }

        return Math.Clamp(value / 10.0, 0.0, 1.0);
    }

    /// <summary>Dates an outcome only from its own reliable row, never an unrelated partial play or acquisition.</summary>
    /// <param name="row">The row supporting the selected outcome.</param>
    /// <returns>The supporting event date, or null for undated opinion or invalid chronology.</returns>
    internal static DateTime? SupportingOutcomeAtUtc(WatchedItemInfo? row)
    {
        if (row?.ConfirmedCompletion is not { } completion || NormalizeExplicitRating(row.UserRating).HasValue)
        {
            return null;
        }

        var utc = completion.CompletedAtUtc;
        return utc > DateTime.UnixEpoch && utc <= DateTime.UtcNow ? utc : null;
    }

    /// <summary>Dates the selected series label from supporting episodes; an undated parent opinion has no episode clock.</summary>
    /// <param name="episodes">Current episode outcomes.</param>
    /// <param name="parentRating">The undated parent-series rating that overrides episode outcomes.</param>
    /// <returns>The latest supporting date, or null when selected evidence is undated.</returns>
    internal static DateTime? SeriesOutcomeAtUtc(IEnumerable<WatchedItemInfo> episodes, double? parentRating)
    {
        if (NormalizeExplicitRating(parentRating).HasValue)
        {
            return null;
        }

        var rows = episodes.ToArray();
        var rated = rows.Where(row => NormalizeExplicitRating(row.UserRating).HasValue).ToArray();
        if (rated.Length > 0)
        {
            return null;
        }

        var supporting = rows.Where(row => row.Played).ToArray();
        if (supporting.Length == 0)
        {
            supporting = rows.Where(row => row.IsFavorite).ToArray();
        }

        var dates = supporting.Select(SupportingOutcomeAtUtc).ToArray();
        return dates.Length > 0 && dates.All(date => date.HasValue) ? dates.Max() : null;
    }

    /// <summary>Computes the explicit series feedback from finite rated episodes, ignoring unrated partial plays.</summary>
    /// <param name="episodes">The series' current outcome rows, never historical feature inputs.</param>
    /// <returns>The mean normalized rating, or null without explicit rating evidence.</returns>
    internal static double? AverageExplicitRatings(IEnumerable<WatchedItemInfo> episodes)
    {
        var ratings = episodes.Where(episode => episode.UserRating is > 0 && double.IsFinite(episode.UserRating.Value))
            .Select(episode => Math.Clamp(episode.UserRating!.Value / 10.0, 0.0, 1.0)).ToArray();
        return ratings.Length > 0 ? ratings.Average() : null;
    }

    /// <summary>
    ///     Collects the union of non-blank genres across all episodes and the first available production year.
    /// </summary>
    /// <param name="episodes">The series' episodes.</param>
    /// <param name="representativeYear">Receives the first available episode production year.</param>
    /// <returns>The case-insensitive union of episode genres.</returns>
    private static HashSet<string> AggregateSeriesGenres(List<WatchedItemInfo> episodes, out int? representativeYear)
    {
        var allGenres = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        representativeYear = null;
        foreach (var ep in episodes)
        {
            allGenres.UnionWith(GenreNormalizer.Set(ep.Genres));

            // Use the first available production year as representative
            representativeYear ??= ep.Year;
        }

        return allGenres;
    }

    /// <summary>
    ///     Aggregates the content-affinity fields (first non-empty franchise; union of countries, inherited tags, writers) across a series' episodes.
    /// </summary>
    /// <param name="episodes">The series' episodes.</param>
    /// <param name="seriesFranchise">Receives the first non-empty TMDb collection name.</param>
    /// <param name="seriesCountries">Receives the union of production countries.</param>
    /// <param name="seriesInheritedTags">Receives the union of inherited tags.</param>
    /// <param name="seriesWriters">Receives the union of writer names.</param>
    private static void AggregateSeriesContentFields(
        List<WatchedItemInfo> episodes,
        out string? seriesFranchise,
        out HashSet<string> seriesCountries,
        out HashSet<string> seriesInheritedTags,
        out HashSet<string> seriesWriters)
    {
        seriesFranchise = null;
        seriesCountries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        seriesInheritedTags = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        seriesWriters = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ep in episodes)
        {
            if (seriesFranchise is null && !string.IsNullOrWhiteSpace(ep.TmdbCollectionName))
            {
                seriesFranchise = ep.TmdbCollectionName;
            }

            seriesCountries.UnionWith(CountryIdentity.Set(ep.ProductionCountries));

            foreach (var t in ep.InheritedTags.Where(static t => !string.IsNullOrWhiteSpace(t)))
            {
                seriesInheritedTags.Add(t);
            }

            foreach (var wn in ep.WriterNames.Where(static w => !string.IsNullOrWhiteSpace(w)))
            {
                seriesWriters.Add(wn);
            }
        }
    }

    /// <summary>
    ///     Computes tag similarity from cached lists.
    /// </summary>
    /// <param name="candidateTags">Tags of the candidate item.</param>
    /// <param name="preferredTags">Preferred tags derived from the user profile.</param>
    /// <returns>Jaccard similarity between the two tag sets.</returns>
    internal static double ComputeTagSimilarityFromCache(
        IReadOnlyList<string> candidateTags,
        HashSet<string> preferredTags)
    {
        if (candidateTags.Count == 0 || preferredTags.Count == 0)
        {
            return 0.0;
        }

        var candidateSet = new HashSet<string>(candidateTags, StringComparer.OrdinalIgnoreCase);
        return SimilarityComputer.ComputeJaccardFromSets(candidateSet, preferredTags);
    }

    /// <summary>
    ///     Rebuilds the billing weight map from cached name and weight lists.
    /// </summary>
    /// <param name="peopleNames">Cached names.</param>
    /// <param name="peopleWeights">Cached weights aligned to names.</param>
    /// <returns>A name to weight map.</returns>
    internal static Dictionary<string, double> BuildBillingMapFromCache(
        IReadOnlyList<string> peopleNames,
        IReadOnlyList<double> peopleWeights)
    {
        var map = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        if (peopleNames.Count == 0 || peopleNames.Count != peopleWeights.Count)
        {
            return map;
        }

        for (var i = 0; i < peopleNames.Count; i++)
        {
            var name = peopleNames[i];
            if (string.IsNullOrWhiteSpace(name))
            {
                continue;
            }

            var weight = peopleWeights[i];
            if (!map.TryGetValue(name, out var existing) || weight > existing)
            {
                map[name] = weight;
            }
        }

        return map;
    }

    /// <summary>
    ///     Computes ContentNearestNeighborScore from cached data.
    /// </summary>
    /// <param name="candidateGenres">Genres of the candidate.</param>
    /// <param name="candidatePeople">People of the candidate.</param>
    /// <param name="candidateStudios">Studios of the candidate.</param>
    /// <param name="watchedGenreSets">Genre sets from watch history.</param>
    /// <param name="watchedPeopleSets">People sets from watch history.</param>
    /// <param name="watchedStudioSets">Studio sets from watch history.</param>
    /// <returns>Content nearest neighbor score.</returns>
    internal static double ComputeContentNearestNeighborFromCache(
        IReadOnlyList<string> candidateGenres,
        IReadOnlyList<string> candidatePeople,
        IReadOnlyList<string> candidateStudios,
        List<HashSet<string>> watchedGenreSets,
        List<HashSet<string>> watchedPeopleSets,
        List<HashSet<string>> watchedStudioSets)
    {
        if (watchedGenreSets.Count == 0 || candidateGenres.Count == 0)
        {
            return 0.0;
        }

        var candidateGenreSet = GenreNormalizer.Set(candidateGenres);
        HashSet<string>? candidatePeopleSet = candidatePeople.Count > 0
            ? new HashSet<string>(candidatePeople, StringComparer.OrdinalIgnoreCase)
            : null;
        HashSet<string>? candidateStudioSet = candidateStudios.Count > 0
            ? new HashSet<string>(candidateStudios, StringComparer.OrdinalIgnoreCase)
            : null;

        return ContentScoring.ComputeContentNearestNeighborScore(
            candidateGenreSet,
            candidatePeopleSet,
            candidateStudioSet,
            watchedGenreSets,
            watchedPeopleSets,
            watchedStudioSets);
    }

    /// <summary>Reconstructs numeric inputs only from the original recommendation's captured metadata.</summary>
    /// <param name="features">New current-contract features, never an existing prediction snapshot.</param>
    /// <param name="recommendation">The original captured recommendation.</param>
    /// <param name="predictionTime">Its original prediction boundary.</param>
    /// <param name="averageYear">Historical user-year preference.</param>
    internal static void ApplyRecommendationNumericMetadata(CandidateFeatures features, RecommendedItem recommendation, DateTime predictionTime, double averageYear)
    {
        var hasCommunityRating = recommendation.CommunityRating is { } community && float.IsFinite(community) && community >= 0;
        var hasCriticRating = recommendation.CriticRating is { } critic && float.IsFinite(critic) && critic >= 0;
        var added = TitleScoringMetadataSnapshot.ValidAddedDate(recommendation.DateCreated);
        var release = TitleScoringMetadataSnapshot.ValidDate(recommendation.PremiereDate) ?? added;
        var hasYear = recommendation.Year is >= 1 and <= 9999;
        features.HasRatingMetadata = hasCommunityRating || hasCriticRating;
        features.CombinedCriticScore = ContentScoring.ComputeCombinedCriticScore(recommendation.CommunityRating, recommendation.CriticRating);
        features.HasRecencyMetadata = release.HasValue;
        features.RecencyScore = release.HasValue ? ContentScoring.ComputeRecencyScore(release.Value, predictionTime) : .5;
        features.HasLibraryAddedMetadata = added.HasValue;
        features.LibraryAddedRecency = added.HasValue ? ContentScoring.ComputeRecencyScore(added.Value, predictionTime) : .5;
        features.HasYearMetadata = hasYear;
        features.YearProximityScore = hasYear ? ContentScoring.ComputeYearProximity(recommendation.Year, averageYear) : .5;
        features.PopularityScore = ContentScoring.ComputePopularityScore(features.CollaborativeScore, features.CombinedCriticScore);
        if (!features.IsExternalCandidate)
        {
            features.HasPopularityMetadata = true;
        }
    }

    /// <summary>Uses dated title observations, never a guessed release date or later provider rating.</summary>
    /// <param name="features">New current-contract features.</param>
    /// <param name="metadata">The owning title's captured numeric observation.</param>
    /// <param name="predictionTime">The original prediction boundary.</param>
    /// <param name="averageYear">Historical user-year preference.</param>
    /// <param name="knownAddedAt">Optional original library-creation event, not a release-date guess.</param>
    internal static void ApplyNumericMetadata(CandidateFeatures features, TitleScoringMetadataSnapshot? metadata, DateTime predictionTime, double averageYear, DateTime? knownAddedAt = null)
    {
        var available = metadata?.At(predictionTime);
        var rating = available?.ObservedCommunityRating(predictionTime);
        var year = available?.ObservedYear(predictionTime);
        var hasRating = rating is { } community && float.IsFinite(community) && community >= 0;
        hasRating |= available?.CriticRating is { } critic && float.IsFinite(critic) && critic >= 0;
        features.HasRatingMetadata = hasRating;
        features.CombinedCriticScore = hasRating ? ContentScoring.ComputeCombinedCriticScore(rating, available?.CriticRating) : .5;
        var release = TitleScoringMetadataSnapshot.ValidDate(available?.ObservedPremiere(predictionTime)) ?? TitleScoringMetadataSnapshot.ValidAddedDate(available?.DateCreated);
        features.HasRecencyMetadata = release.HasValue;
        features.RecencyScore = release.HasValue ? ContentScoring.ComputeRecencyScore(release.Value, predictionTime) : .5;
        var added = TitleScoringMetadataSnapshot.ValidAddedDate(available?.DateCreated) ?? (knownAddedAt is { } date && date > DateTime.UnixEpoch && date <= predictionTime ? date : null);
        features.HasLibraryAddedMetadata = added.HasValue;
        features.LibraryAddedRecency = added.HasValue ? ContentScoring.ComputeRecencyScore(added.Value, predictionTime) : .5;
        features.HasYearMetadata = year is >= 1 and <= 9999;
        features.YearProximityScore = features.HasYearMetadata == true ? ContentScoring.ComputeYearProximity(year, averageYear) : .5;
        features.PopularityScore = ContentScoring.ComputePopularityScore(features.CollaborativeScore, features.CombinedCriticScore);
        if (!features.IsExternalCandidate)
        {
            features.HasPopularityMetadata = true;
        }
    }

    internal static double ComputeSeriesCompletability(WatchedItemInfo? row, DateTime cutoff)
    {
        if (row is null)
        {
            return EngineConstants.SeriesCompletabilityNeutral;
        }

        var series = row.SeriesId.GetValueOrDefault() != Guid.Empty || string.Equals(row.ItemType, "Series", StringComparison.OrdinalIgnoreCase);
        var available = row.ScoringMetadata?.At(cutoff);
        var identity = available?.TitleIdentity() ?? new TitleMetadataSnapshot
        {
            TmdbId = row.SeriesId.GetValueOrDefault() != Guid.Empty ? row.SeriesTmdbId : row.TmdbId, MediaType = series ? "tv" : "movie"
        };
        var native = row.ScoringMetadata is null ? row.SeriesStatus : available?.SeriesStatus;
        var end = row.ScoringMetadata is null ? row.EndDate : available?.EndDate;
        return EngineConstants.ComputeSeriesCompletability(series, ContentAffinityResolver.ResolveSeriesStatus(native, row.TitleMetadata, identity, cutoff), end.HasValue);
    }

    internal static double ComputeSeriesCompletability(RecommendedItem row, DateTime cutoff)
    {
        var series = string.Equals(row.ItemType, "Series", StringComparison.OrdinalIgnoreCase);
        var available = row.ScoringMetadata?.SourceItemId == row.ItemId && row.ScoringMetadata.IsSeries == series ? row.ScoringMetadata.At(cutoff) : null;
        var identity = available?.TitleIdentity() ?? new TitleMetadataSnapshot { TmdbId = row.TmdbId, MediaType = series ? "tv" : "movie" };
        var native = row.ScoringMetadata is null ? row.SeriesStatus : available?.SeriesStatus;
        var end = row.ScoringMetadata is null ? row.EndDate : available?.EndDate;
        return EngineConstants.ComputeSeriesCompletability(series, ContentAffinityResolver.ResolveSeriesStatus(native, row.TitleMetadata, identity, cutoff), end.HasValue);
    }

    /// <summary>
    ///     Computes subtitle language affinity from cached data.
    /// </summary>
    /// <param name="candidateSubtitleLanguages">Subtitle languages of the candidate.</param>
    /// <param name="userProfile">User profile with language preferences.</param>
    /// <returns>Subtitle language affinity score.</returns>
    internal static double ComputeSubtitleLanguageAffinityFromCache(
        IReadOnlyList<string> candidateSubtitleLanguages,
        UserWatchProfile userProfile)
    {
        if (candidateSubtitleLanguages.Count == 0 || userProfile.SubtitleLanguageProfile.Count == 0)
        {
            return 0.5;
        }

        return ComputeBestLanguageAffinity(
            candidateSubtitleLanguages,
            userProfile.PrimarySubtitleLanguage,
            userProfile.PreferredSubtitleLanguages,
            userProfile.ToleratedSubtitleLanguages,
            userProfile.SubtitleLanguageProfile);
    }

    /// <summary>
    ///     Computes audio language affinity from cached data.
    /// </summary>
    /// <param name="candidateAudioLanguages">Audio languages of the candidate.</param>
    /// <param name="userProfile">User profile with language preferences.</param>
    /// <returns>Language affinity score.</returns>
    internal static double ComputeLanguageAffinityFromCache(
        IReadOnlyList<string> candidateAudioLanguages,
        UserWatchProfile userProfile)
    {
        if (candidateAudioLanguages.Count == 0 || userProfile.LanguageProfile.Count == 0)
        {
            return 0.5;
        }

        return ComputeBestLanguageAffinity(
            candidateAudioLanguages,
            userProfile.PrimaryLanguage,
            userProfile.PreferredLanguages,
            userProfile.ToleratedLanguages,
            userProfile.LanguageProfile);
    }

    /// <summary>Checks language-input availability without calling a sparse, unlabelled track list a genuine mismatch.</summary>
    /// <param name="languages">Captured normalized available languages, or null when unknown.</param>
    /// <param name="languageProfile">Actual choices and forced exposure, kept distinct.</param>
    /// <param name="hasMetadata">Whether every track's language was identified; null preserves legacy list provenance.</param>
    /// <returns>Whether the affinity is suitable as an observed ML coordinate.</returns>
    internal static bool HasLanguageEvidence(IReadOnlyList<string>? languages, IDictionary<string, LanguageProfileEntry> languageProfile, bool? hasMetadata = null)
        => hasMetadata != false && languageProfile.Values.Any(entry => entry is { ChosenCount: > 0 }) && languages is { Count: > 0 }
            && languages.All(language => LanguageIdentity.GetIso6391Code(language) is not null);

    /// <summary>
    ///     Core language affinity logic.
    /// </summary>
    /// <param name="candidateLanguages">Candidate languages.</param>
    /// <param name="primaryLang">Descriptive primary usage, used only to break equal active-choice counts.</param>
    /// <param name="preferredLangs">Preferred languages.</param>
    /// <param name="toleratedLangs">Tolerated languages.</param>
    /// <param name="languageProfile">Full language profile.</param>
    /// <returns>Score between 0.1 and 1.0.</returns>
    internal static double ComputeBestLanguageAffinity(
        IEnumerable<string> candidateLanguages,
        string? primaryLang,
        IReadOnlySet<string> preferredLangs,
        IReadOnlySet<string> toleratedLangs,
        IDictionary<string, LanguageProfileEntry> languageProfile)
    {
        if (!languageProfile.Values.Any(entry => entry is { ChosenCount: > 0 }))
        {
            // Forced exposure cannot establish a mismatch for an untried language.
            return 0.5;
        }

        var bestAffinity = 0.1;
        var chosenPrimary = PrimaryChosenLanguage(languageProfile, primaryLang);

        foreach (var lang in candidateLanguages)
        {
            double affinity;

            if (chosenPrimary is not null && string.Equals(lang, chosenPrimary, StringComparison.OrdinalIgnoreCase))
            {
                affinity = 1.0;
            }
            else if (preferredLangs.Contains(lang) && languageProfile.TryGetValue(lang, out var preferred) && preferred is { ChosenCount: > 0 })
            {
                affinity = 0.85;
            }
            else if (toleratedLangs.Contains(lang))
            {
                affinity = 0.5;
            }
            else if (languageProfile.ContainsKey(lang))
            {
                affinity = 0.3;
            }
            else
            {
                affinity = 0.1;
            }

            if (affinity > bestAffinity)
            {
                bestAffinity = affinity;
            }

            if (bestAffinity >= 1.0)
            {
                break;
            }
        }

        return bestAffinity;
    }

    private static string? PrimaryChosenLanguage(IDictionary<string, LanguageProfileEntry> profile, string? usagePrimary)
    {
        var maximumChoices = profile.Values.Where(entry => entry is { ChosenCount: > 0 })
            .Select(entry => entry.ChosenCount).DefaultIfEmpty(0).Max();
        if (maximumChoices == 0)
        {
            return null;
        }

        if (usagePrimary is not null && profile.TryGetValue(usagePrimary, out var primary) && primary is not null && primary.ChosenCount == maximumChoices)
        {
            return usagePrimary;
        }

        return profile.Where(entry => entry.Value is not null && entry.Value.ChosenCount == maximumChoices)
            .Select(entry => entry.Key).OrderBy(language => language, StringComparer.OrdinalIgnoreCase).First();
    }

    private static NeighborInputs BuildNeighborInputs(UserWatchProfile profile, CreditPreferenceProfile credits, IReadOnlyDictionary<Guid, TitleMetadataSnapshot?>? producers, DateTime predictionTime)
    {
        var rows = profile.WatchedItems.Where(row => row.HasMeaningfulInteraction()).ToArray();
        return new NeighborInputs(
            rows.Select(row => GenreNormalizer.Set(row.Genres)).ToList(),
            rows.Select(row => credits.Keys(CreditPreferenceProfile.Resolve(row))).ToList(),
            rows.Select(row => new HashSet<string>(ProducerEvidence.ForWatch(row, producers, predictionTime) ?? [], StringComparer.Ordinal)).ToList());
    }

    /// <summary>One metadata boundary for aggregated historical series features; never an outcome label.</summary>
    internal sealed record SeriesFeatureInputs
    {
        public required Dictionary<string, double> GenrePreferences { get; init; }
        public Dictionary<Guid, double> CoOccurrence { get; init; } = [];
        public double CollaborativeMax { get; init; }
        public double AvgYear { get; init; }
        public required PreferenceBuilder.GenreExposureAnalysis GenreExposure { get; init; }
        public Dictionary<Guid, HashSet<string>> CachedPeopleLookup { get; init; } = [];
        public IReadOnlyDictionary<string, double> PreferredPeopleWeights { get; init; } = new Dictionary<string, double>();
        public HashSet<string> PreferredStudios { get; init; } = [];
        public Dictionary<Guid, IReadOnlyList<string>> ItemTagsLookup { get; init; } = [];
        public HashSet<string> PreferredTags { get; init; } = [];
        public IReadOnlyDictionary<string, double> PreferredFranchises { get; init; } = new Dictionary<string, double>();
        public IReadOnlyDictionary<string, double> PreferredCountries { get; init; } = new Dictionary<string, double>();
        public HashSet<string> PreferredInheritedTags { get; init; } = [];
        public IReadOnlyDictionary<string, double> PreferredWriterWeights { get; init; } = new Dictionary<string, double>();
        public IReadOnlyDictionary<string, double>? GenreStudioIdf { get; init; }
        public DateTime OrganicFallbackTimestamp { get; init; } = DateTime.UnixEpoch;
        public ContentScoring.SeriesAffinityContext? SeriesAffinityContext { get; init; }
        public double? ParentSeriesRating { get; init; }
        public int SeriesTmdbId { get; init; }
        public double CollectionProgressionBoost { get; init; }
        public SeriesMetadata? SeriesMetadata { get; init; }
    }

    internal sealed record SeriesMetadata(ContentFitProfile? ContentFit = null, IReadOnlyDictionary<Guid, TitleMetadataSnapshot?>? ProducerMetadata = null, CreditPreferenceProfile? Credits = null, CreditMetadataSnapshot? CandidateCredits = null, NeighborInputs? Neighbors = null, ProducerPreferenceProfile? ProducerPreferences = null, (DateTime CapturedAtUtc, IReadOnlyList<string> Tags)? CandidateTagCapture = null);

    /// <summary>Aligned, already scoped historical neighbor facets; metadata is not reacquired per aggregate.</summary>
    internal sealed record NeighborInputs(List<HashSet<string>> Genres, List<HashSet<string>> People, List<HashSet<string>> Studios);
}
