using System;
using System.Collections.Generic;
using System.Linq;
using System.Security.Cryptography;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.TV;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;

/// <summary>
///     Handles diversity re-ranking (MMR) and series deduplication
///     to ensure recommendation lists are varied and non-repetitive.
/// </summary>
internal static class DiversityReranker
{
    /// <summary>
    ///     Multiplier that widens the MMR candidate pool relative to the requested result count.
    /// </summary>
    internal const int MmrPoolFactor = 5;

    /// <summary>
    ///     Multiplier for the wider "exploration" candidate band. For count = 20 the widened band spans ranks 20 × MmrPoolFactor ..
    /// </summary>
    internal const int ExplorationPoolFactor = 20;

    // Precondition: result list must not contain duplicate objects (same reference).
    // bestPerSeries maps seriesId to index in result; index validity relies on no mid-loop list compaction.

    /// <summary>
    ///     Deduplicates series entries: when episodes or seasons from the same series appear as separate candidates, keeps only the highest-scored entry per series.
    /// </summary>
    /// <param name="scored">The scored candidate list (may contain duplicate series).</param>
    /// <param name="providerIdentity">Optional verified title identity from the generation's captured alias lookup.</param>
    /// <param name="titleKey">Optional frozen typed-title key, including native and physical fallbacks.</param>
    /// <returns>A deduplicated list with at most one entry per series.</returns>
    internal static List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)>
        DeduplicateSeries(
            List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)> scored, Func<BaseItem, int>? providerIdentity = null, Func<BaseItem, string>? titleKey = null)
    {
        var result = new List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)>(scored.Count);
        var bestPerSeries = new Dictionary<string, int>(StringComparer.Ordinal);

        foreach (var entry in scored.OrderByDescending(entry => entry.Score).ThenBy(entry => titleKey?.Invoke(entry.Item) ?? StableTitleKey(entry.Item, providerIdentity?.Invoke(entry.Item) ?? 0), StringComparer.Ordinal).ThenBy(entry => entry.Item.Id))
        {
            Guid? seriesId = ResolveSeriesId(entry.Item);

            if (seriesId is null)
            {
                result.Add(entry);
                continue;
            }

            var key = ResolveCanonicalSeriesKey(entry.Item, seriesId.Value, providerIdentity, titleKey);
            if (bestPerSeries.TryGetValue(key, out var existingIdx))
            {
                if (entry.Score > result[existingIdx].Score)
                {
                    result[existingIdx] = entry;
                    bestPerSeries[key] = existingIdx;
                }
            }
            else
            {
                bestPerSeries[key] = result.Count;
                result.Add(entry);
            }
        }

        return result;
    }

    private static string ResolveCanonicalSeriesKey(BaseItem item, Guid seriesId, Func<BaseItem, int>? providerIdentity, Func<BaseItem, string>? titleKey)
    {
        if (titleKey is not null && item is Series)
        {
            return titleKey(item);
        }

        var canonical = providerIdentity?.Invoke(item) ?? 0;
        if (canonical <= 0)
        {
            canonical = DirectTmdbId(item);
        }

        return item is Series && canonical is > 0 and var tmdb
            ? "tmdb:tv:" + tmdb.ToString(System.Globalization.CultureInfo.InvariantCulture)
            : "physical:tv:" + seriesId.ToString("N");
    }

    /// <summary>Provides a stable typed-title tie key, with unknown titles isolated by their physical key.</summary>
    /// <param name="item">The candidate physical title.</param>
    /// <param name="verifiedTmdbId">Optional independently verified alias identity from the captured generation.</param>
    /// <param name="useNativeFallback">Whether an unknown supplied identity may fall back to current native provider metadata.</param>
    /// <returns>A process-independent title ordering key.</returns>
    internal static string StableTitleKey(BaseItem item, int verifiedTmdbId = 0, bool useNativeFallback = true)
    {
        var tmdb = verifiedTmdbId;
        if (tmdb <= 0 && useNativeFallback)
        {
            tmdb = DirectTmdbId(item);
        }

        if (tmdb <= 0)
        {
            return "physical:" + item.Id.ToString("N");
        }

        var type = item is Series or Episode or Season ? "tv:" : "movie:";
        return type + tmdb.ToString("D10", System.Globalization.CultureInfo.InvariantCulture);
    }

    private static int DirectTmdbId(BaseItem item) => TmdbLibraryMapper.TryGetTmdbId(item, out var id) ? id : 0;

    /// <summary>
    ///     Resolves the series identifier used for deduplication from a candidate item. Episodes and seasons resolve to their parent series id; a series resolves to its own id.
    /// </summary>
    /// <param name="item">The candidate item.</param>
    /// <returns>The series id to dedupe on, or <c>null</c> for non-series items.</returns>
    private static Guid? ResolveSeriesId(BaseItem item)
    {
        return item switch
        {
            Episode ep => ep.SeriesId != Guid.Empty ? ep.SeriesId : null,
            Season season => season.SeriesId != Guid.Empty ? season.SeriesId : null,
            Series s => s.Id != Guid.Empty ? s.Id : null,
            _ => null
        };
    }

    /// <summary>
    ///     Runs MMR-based diversity re-ranking and reserves tail slots for exploration within available evidenced interests, with generic backfill when matches are scarce.
    /// </summary>
    /// <param name="candidates">The scored candidate list.</param>
    /// <param name="count">The target number of recommendations.</param>
    /// <param name="seed">
    ///     Optional deterministic seed for the exploration sampler.
    ///     Callers MUST use a process-stable hash (e.g. <c>RecommendationEngine.ComputeStableSeed(userId, dayNumber)</c>
    ///     or <c>RecommendationEngine.ComputeStableSeed(userId, batchGeneration)</c>) - <see cref="HashCode.Combine{T1,T2}"/>
    ///     is randomised per process and would reshuffle the same (userId, day) tuple after every
    ///     Jellyfin restart, defeating the "stable within one day" contract exploration relies on.
    /// </param>
    /// <param name="contentSupported">Optional prediction-time coherent-interest membership, independent of model score.</param>
    /// <param name="tasteLanes">Optional title-balanced interest identities for supported candidates.</param>
    /// <param name="targetSeriesShare">Optional soft personal media mix, independent of recorded scores.</param>
    /// <param name="retainedInterests">Dated coherent interests below the current-support threshold, eligible for at most one already-reserved exploration slot.</param>
    /// <returns>The diversified selection of at most <paramref name="count"/> scored candidates.</returns>
    internal static List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)>
        ApplyDiversityReranking(
            List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)> candidates,
            int count,
            int? seed = null,
            IReadOnlySet<Guid>? contentSupported = null,
            IReadOnlyDictionary<Guid, Guid>? tasteLanes = null,
            double? targetSeriesShare = null,
            IReadOnlySet<Guid>? retainedInterests = null)
        => ApplyDiversityWithMetadata(candidates, count, new SelectionMetadata(seed, contentSupported, tasteLanes, targetSeriesShare, retainedInterests));

    /// <summary>Runs the same MMR and bounded exploration selection with one metadata boundary.</summary>
    /// <param name="candidates">The scored candidates.</param>
    /// <param name="count">The bounded result count.</param>
    /// <param name="metadata">The captured interest and producer inputs.</param>
    /// <returns>The diversified selected candidates.</returns>
    internal static List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)> ApplyDiversityWithMetadata(
        List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)> candidates, int count, SelectionMetadata metadata)
    {
        var seed = metadata.Seed;
        var contentSupported = metadata.ContentSupported;
        var tasteLanes = metadata.TasteLanes;
        var targetSeriesShare = metadata.TargetSeriesShare;
        var retainedInterests = metadata.RetainedInterests;
        var producerMetadata = metadata.ProducerMetadata;
        if (count <= 0)
        {
            return [];
        }

        if (candidates.Count <= count)
        {
            return candidates.OrderByDescending(c => c.Score - ExposurePenalty(metadata.ExposurePenalties, c.Item.Id)).ThenBy(c => metadata.TitleKey?.Invoke(c.Item) ?? StableTitleKey(c.Item, producerMetadata?.Invoke(c.Item)?.TmdbId ?? 0), StringComparer.Ordinal).ThenBy(c => c.Item.Id).DistinctBy(candidate => candidate.Item.Id).ToList();
        }

        var selected = new List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)>(count);
        // Rank the entire candidate list once and split into two disjoint pools: * mmrPool: top count·MmrPoolFactor for the diversity-aware relevance selection.
        var ranked = candidates.OrderByDescending(c => c.Score - ExposurePenalty(metadata.ExposurePenalties, c.Item.Id)).ThenBy(c => metadata.TitleKey?.Invoke(c.Item) ?? StableTitleKey(c.Item, producerMetadata?.Invoke(c.Item)?.TmdbId ?? 0), StringComparer.Ordinal).ThenBy(c => c.Item.Id).DistinctBy(candidate => candidate.Item.Id).ToList();
        var suitable = ranked.Where(candidate => candidate.Score >= EngineConstants.MinimumPersonalSelectionScore).ToList();
        if (suitable.Count >= count)
        {
            // Coherent-interest and exploration slots must not override the current
            // model's low assessment when a full suitable selection is available.
            // No identity is banned: a stronger new score restores suitability, while
            // scarce alternatives retain the existing matching backfill behaviour.
            ranked = suitable;
        }

        var mmrPoolSize = Math.Min(ranked.Count, count * MmrPoolFactor);
        var explorationPoolSize = Math.Min(ranked.Count, count * ExplorationPoolFactor);
        var remaining = ranked.Where((candidate, rank) => rank < mmrPoolSize || contentSupported?.Contains(candidate.Item.Id) == true).ToList();

        // Multi-dimensional similarity caches: genre (50% weight), studio (30% weight), production year (20% weight).
        var similarity = new SimilarityCache(producerMetadata, metadata.ExposurePenalties, metadata.TitleKey);

        // Fill most slots via MMR, reserving the last few slots for random exploration picks. This guarantees the model receives diverse feedback while keeping the list relevance-dominated.
        var proportionalCap = Math.Max(1, count / EngineConstants.ExplorationSlotDivisor);
        var explorationSlots = Math.Min(
            EngineConstants.ExplorationSlotCount,
            Math.Min(proportionalCap, Math.Max(0, count - 1)));
        var mmrSlotCount = count - explorationSlots;

        RunMmrSelection(remaining, selected, similarity, mmrSlotCount, contentSupported, tasteLanes, targetSeriesShare);

        // Build the disjoint exploration pool: * Start with the widened band ranks[mmrPoolSize .. explorationPoolSize].
        if (selected.Count < count)
        {
            FillExplorationSlots(ranked, remaining, selected, count, mmrPoolSize, explorationPoolSize, new ExplorationContext(seed, retainedInterests, metadata.ExposurePenalties, contentSupported));
        }

        return selected;
    }

    /// <summary>
    ///     Greedily selects mmrSlotCount items from remaining into selected using Maximal Marginal Relevance: each pick maximises relevance minus similarity to already-selected items.
    /// </summary>
    private static void RunMmrSelection(
        List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)> remaining,
        List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)> selected,
        SimilarityCache similarity,
        int mmrSlotCount,
        IReadOnlySet<Guid>? contentSupported,
        IReadOnlyDictionary<Guid, Guid>? tasteLanes,
        double? targetSeriesShare)
    {
        var represented = new HashSet<Guid>();
        while (selected.Count < mmrSlotCount && remaining.Count > 0)
        {
            var bestIdx = FindSupportedMmrIndex(remaining, selected, similarity, contentSupported, tasteLanes, represented, targetSeriesShare);

            if (bestIdx >= 0)
            {
                var chosen = remaining[bestIdx];
                represented.Add(tasteLanes?.GetValueOrDefault(chosen.Item.Id, chosen.Item.Id) ?? chosen.Item.Id);
                selected.Add(chosen);
                remaining.RemoveAll(candidate => candidate.Item.Id == chosen.Item.Id);
            }
            else
            {
                break;
            }
        }
    }

    private static int FindSupportedMmrIndex(
        List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)> remaining,
        List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)> selected,
        SimilarityCache similarity,
        IReadOnlySet<Guid>? contentSupported,
        IReadOnlyDictionary<Guid, Guid>? tasteLanes,
        HashSet<Guid> represented,
        double? targetSeriesShare)
    {
        var supported = contentSupported is { Count: > 0 }
            ? remaining.Where(candidate => contentSupported.Contains(candidate.Item.Id)).ToList()
            : [];
        var newInterests = tasteLanes is null ? [] : supported.Where(candidate => !represented.Contains(tasteLanes.GetValueOrDefault(candidate.Item.Id, candidate.Item.Id))).ToList();
        if (newInterests.Count > 0)
        {
            supported = newInterests;
        }

        var search = supported.Count > 0 ? supported : remaining;
        var found = FindBestMmrIndex(search, selected, similarity, targetSeriesShare);
        return found >= 0 && supported.Count > 0 ? remaining.IndexOf(search[found]) : found;
    }

    /// <summary>
    ///     Finds the index in of the item that maximises the MMR score (relevance minus similarity to any already- item), or -1 when is empty.
    /// </summary>
    private static int FindBestMmrIndex(
        List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)> remaining,
        List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)> selected,
        SimilarityCache similarity,
        double? targetSeriesShare)
    {
        var bestIdx = -1;
        var bestMmrScore = double.MinValue;
        var selectedSeries = selected.Count(candidate => candidate.Item is Series);

        for (var i = 0; i < remaining.Count; i++)
        {
            var relevance = similarity.SelectionUtility(remaining[i].Item.Id, remaining[i].Score);
            var candidateItem = remaining[i].Item;
            // Keep this inner maximum allocation-free; comparisons also ignore NaN/nonpositive values.
            var maxSimilarity = 0.0;
            for (var selectedIndex = 0; selectedIndex < selected.Count; selectedIndex++)
            {
                var sim = similarity.Compute(candidateItem, selected[selectedIndex].Item);
                if (sim > maxSimilarity)
                {
                    maxSimilarity = sim;
                }
            }

            var mmrScore = (EngineConstants.MmrLambda * relevance) - ((1.0 - EngineConstants.MmrLambda) * maxSimilarity)
                + MediaTypeBalance.Adjustment(candidateItem is Series, selected.Count, selectedSeries, targetSeriesShare);

            if (mmrScore > bestMmrScore || (ExactNumericTie(mmrScore, bestMmrScore) && bestIdx >= 0
                && CompareTitles(candidateItem, remaining[bestIdx].Item, similarity) < 0))
            {
                bestMmrScore = mmrScore;
                bestIdx = i;
            }
        }

        return bestIdx;
    }

    private static int CompareTitles(BaseItem first, BaseItem second, SimilarityCache similarity)
    {
        var title = string.CompareOrdinal(similarity.TitleKey(first), similarity.TitleKey(second));
        return title != 0 ? title : first.Id.CompareTo(second.Id);
    }

    private static bool ExactNumericTie(double first, double second)
    {
        if (double.IsNaN(first) || double.IsNaN(second))
        {
            return false;
        }

        var firstBits = BitConverter.DoubleToInt64Bits(first);
        var secondBits = BitConverter.DoubleToInt64Bits(second);
        return NormalizeZeroBits(firstBits) == NormalizeZeroBits(secondBits);
    }

    private static long NormalizeZeroBits(long bits) => (bits & long.MaxValue) == 0 ? 0 : bits;

    /// <summary>
    ///     Fills the reserved exploration slots (up to ) from a widened candidate band plus the MMR-pool leftovers, sampling randomly with a caller-supplied deterministic seed (or Shared when none is provided).
    /// </summary>
    private static void FillExplorationSlots(
        List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)> ranked,
        List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)> remaining,
        List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)> selected,
        int count,
        int mmrPoolSize,
        int explorationPoolSize,
        ExplorationContext context)
    {
        var mmrSelectedIds = new HashSet<Guid>(selected.Count);
        foreach (var s in selected)
        {
            mmrSelectedIds.Add(s.Item.Id);
        }

        var explorationPool = new List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)>();
        var explorationIds = new HashSet<Guid>();
        for (var i = mmrPoolSize; i < explorationPoolSize; i++)
        {
            if (!mmrSelectedIds.Contains(ranked[i].Item.Id) && explorationIds.Add(ranked[i].Item.Id))
            {
                explorationPool.Add(ranked[i]);
            }
        }

        // Fall back to the MMR-pool leftovers when the widened band is exhausted so that small libraries still get exploration signal (this preserves the previous behaviour as a floor rather than as the only source).
        explorationPool.AddRange(remaining.Where(entry => !mmrSelectedIds.Contains(entry.Item.Id) && explorationIds.Add(entry.Item.Id)));

        // Age weakens current preference strength, not the existence of a verified
        // thematic match. Preserve one bounded opportunity without changing scores,
        // first-choice ranking or treating random unseen media as rejected feedback.
        var retained = ranked.Where(entry => context.RetainedInterests?.Contains(entry.Item.Id) == true && !mmrSelectedIds.Contains(entry.Item.Id)).Take(1).ToArray();
        if (retained.Length > 0 && selected.Count < count)
        {
            selected.Add(retained[0]);
            explorationPool.RemoveAll(entry => entry.Item.Id == retained[0].Item.Id);
        }

        if (explorationPool.Count <= 0)
        {
            return;
        }

        // Seeded selection uses stable cryptographic identity priorities, not a
        // predictable random generator. Unseeded requests use the platform CSPRNG.
        if (context.Seed.HasValue)
        {
            var seed = context.Seed.Value.ToString(System.Globalization.CultureInfo.InvariantCulture);
            explorationPool = explorationPool.OrderBy(entry => context.ContentSupported?.Contains(entry.Item.Id) != true)
                .ThenBy(entry => ExposurePenalty(context.ExposurePenalties, entry.Item.Id))
                .ThenBy(entry => TrainingExample.CreateObservationId(Guid.Empty, $"exploration:{seed}:{entry.Item.Id:N}")).ToList();
        }

        var explorationCount = Math.Min(count - selected.Count, explorationPool.Count);
        for (var e = 0; e < explorationCount; e++)
        {
            var randIdx = context.Seed.HasValue ? 0 : RandomExplorationIndex(explorationPool, context.ExposurePenalties, context.ContentSupported);
            selected.Add(explorationPool[randIdx]);
            explorationPool.RemoveAt(randIdx);
        }
    }

    private static int RandomExplorationIndex(IReadOnlyList<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)> pool, IReadOnlyDictionary<Guid, double>? penalties, IReadOnlySet<Guid>? contentSupported)
    {
        var available = pool.Select((entry, index) => (Entry: entry, Index: index)).ToArray();
        var supported = available.Where(entry => contentSupported?.Contains(entry.Entry.Item.Id) == true).ToArray();
        if (supported.Length > 0)
        {
            available = supported;
        }

        var minimum = available.Min(entry => ExposurePenalty(penalties, entry.Entry.Item.Id));
        var preferred = available
            .Where(entry => ExposurePenalty(penalties, entry.Entry.Item.Id) <= minimum + 1e-12).Select(entry => entry.Index).ToArray();
        return preferred[RandomNumberGenerator.GetInt32(preferred.Length)];
    }

    private static double ExposurePenalty(IReadOnlyDictionary<Guid, double>? penalties, Guid item)
        => penalties?.TryGetValue(item, out var value) == true && double.IsFinite(value) && value > 0 ? Math.Min(.30, value) : 0;

    private sealed record ExplorationContext(int? Seed, IReadOnlySet<Guid>? RetainedInterests, IReadOnlyDictionary<Guid, double>? ExposurePenalties, IReadOnlySet<Guid>? ContentSupported);

    /// <summary>
    ///     Caches per-item genre/studio/year metadata and computes multi-dimensional similarity between two items.
    /// </summary>
    private sealed class SimilarityCache
    {
        private readonly Func<BaseItem, TitleMetadataSnapshot?>? _producerMetadata;
        private readonly IReadOnlyDictionary<Guid, double>? _exposurePenalties;
        private readonly Func<BaseItem, string>? _titleKey;

        private readonly Dictionary<Guid, HashSet<string>> _genreSetCache = new();
        private readonly Dictionary<Guid, HashSet<string>> _studioSetCache = new();
        private readonly Dictionary<Guid, int?> _yearCache = new();
        private readonly Dictionary<Guid, string> _titleKeyCache = new();

        public SimilarityCache()
            : this(null)
        {
        }

        internal SimilarityCache(Func<BaseItem, TitleMetadataSnapshot?>? producerMetadata)
            : this(producerMetadata, null)
        {
        }

        internal SimilarityCache(Func<BaseItem, TitleMetadataSnapshot?>? producerMetadata, IReadOnlyDictionary<Guid, double>? exposurePenalties, Func<BaseItem, string>? titleKey = null)
        {
            _producerMetadata = producerMetadata;
            _exposurePenalties = exposurePenalties;
            _titleKey = titleKey;
        }

        internal double SelectionUtility(Guid item, double score) => score - ExposurePenalty(_exposurePenalties, item);

        internal string TitleKey(BaseItem item)
        {
            if (!_titleKeyCache.TryGetValue(item.Id, out var key))
            {
                key = _titleKey?.Invoke(item) ?? StableTitleKey(item, _producerMetadata?.Invoke(item)?.TmdbId ?? 0);
                _titleKeyCache[item.Id] = key;
            }

            return key;
        }

        /// <summary>
        ///     Multi-dimensional similarity between two items. Dimensions: genre (50%), studio (30%), era (20%, Gaussian with σ=10yr).
        /// </summary>
        /// <param name="a">The first item.</param>
        /// <param name="b">The second item.</param>
        /// <returns>The similarity score in the range 0-1.</returns>
        public double Compute(BaseItem a, BaseItem b)
        {
            return ComputeItemSimilarity(
                GetOrCreateGenreSet(a),
                GetOrCreateGenreSet(b),
                GetOrCreateStudioSet(a),
                GetOrCreateStudioSet(b),
                GetOrCreateYear(a),
                GetOrCreateYear(b));
        }

        // Multi-dimensional similarity between two items. Dimensions: genre (50%), studio (30%), era (20%, Gaussian with σ=10yr).
        private static double ComputeItemSimilarity(
            HashSet<string> genreA,
            HashSet<string> genreB,
            HashSet<string> studioA,
            HashSet<string> studioB,
            int? yearA,
            int? yearB)
        {
            var weightedSimilarity = 0.0;
            var availableWeight = 0.0;
            var hasStrongDimension = false;

            if (genreA.Count > 0 && genreB.Count > 0)
            {
                weightedSimilarity += 0.5 * SimilarityComputer.ComputeJaccardFromSets(genreA, genreB);
                availableWeight += 0.5;
                hasStrongDimension = true;
            }

            if (studioA.Count > 0 && studioB.Count > 0)
            {
                weightedSimilarity += 0.3 * SimilarityComputer.ComputeJaccardFromSets(studioA, studioB);
                availableWeight += 0.3;
                hasStrongDimension = true;
            }

            if (yearA.HasValue && yearB.HasValue)
            {
                var diff = Math.Abs((double)yearA.Value - yearB.Value);
                var yearSim = Math.Exp(-diff * diff / EngineConstants.YearProximityDenominator);
                weightedSimilarity += 0.2 * yearSim;
                availableWeight += 0.2;
            }

            // No shared dimensions -> not enough data to judge similarity, treat as unrelated.
            if (availableWeight <= 0.0)
            {
                return 0.0;
            }

            // Year-only case: skip renormalisation.
            if (!hasStrongDimension)
            {
                return weightedSimilarity;
            }

            return weightedSimilarity / availableWeight;
        }

        private HashSet<string> GetOrCreateGenreSet(BaseItem item)
        {
            if (!_genreSetCache.TryGetValue(item.Id, out var set))
            {
                set = GenreNormalizer.Set(item.Genres);
                _genreSetCache[item.Id] = set;
            }

            return set;
        }

        private HashSet<string> GetOrCreateStudioSet(BaseItem item)
        {
            if (!_studioSetCache.TryGetValue(item.Id, out var set))
            {
                set = new HashSet<string>(ProducerEvidence.Keys(_producerMetadata?.Invoke(item)) ?? [], StringComparer.Ordinal);
                _studioSetCache[item.Id] = set;
            }

            return set;
        }

        private int? GetOrCreateYear(BaseItem item)
        {
            if (!_yearCache.TryGetValue(item.Id, out var y))
            {
                y = item.ProductionYear;
                _yearCache[item.Id] = y;
            }

            return y;
        }
    }

    /// <summary>Groups captured interest and producer evidence without changing the selection algorithm.</summary>
    internal sealed record SelectionMetadata(int? Seed = null, IReadOnlySet<Guid>? ContentSupported = null, IReadOnlyDictionary<Guid, Guid>? TasteLanes = null, double? TargetSeriesShare = null, IReadOnlySet<Guid>? RetainedInterests = null, Func<BaseItem, TitleMetadataSnapshot?>? ProducerMetadata = null, IReadOnlyDictionary<Guid, double>? ExposurePenalties = null, Func<BaseItem, string>? TitleKey = null);
}
