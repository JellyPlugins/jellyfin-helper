using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Recommendation.Engine;

/// <summary>
///     Tests for DiversityReranker: contract of ApplyDiversityReranking on edge cases (empty input, zero count).
/// </summary>
public class DiversityRerankerTests
{
    [Fact]
    public void CapturedUnknownTitleKeyDoesNotBorrowLiveNativeIdentityWhileDefaultFallbackAndVerifiedIdentityRemainUnchanged()
    {
        var item = new Series { Id = Guid.NewGuid(), ProviderIds = new() { ["Tmdb"] = "999" } };
        Assert.Equal("physical:" + item.Id.ToString("N"), DiversityReranker.StableTitleKey(item, 0, useNativeFallback: false));
        Assert.Equal("tv:0000000999", DiversityReranker.StableTitleKey(item, 0));
        Assert.Equal("tv:0000000001", DiversityReranker.StableTitleKey(item, 1, useNativeFallback: false));
        Assert.Equal("tv:0000000001", DiversityReranker.StableTitleKey(item, 1));
        Assert.Equal("999", item.ProviderIds["Tmdb"]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CapturedTvIdentitySurvivesLiveProviderChangesForGroupingAndOrdering(bool sameCapturedTitle)
    {
        var first = new Series { Id = new Guid(1, 0, 0, new byte[8]), ProviderIds = new() { ["Tmdb"] = "901" } };
        var second = new Series { Id = new Guid(2, 0, 0, new byte[8]), ProviderIds = new() { ["Tmdb"] = "900" } };
        int Captured(BaseItem item) => item.Id == first.Id || sameCapturedTitle ? 900 : 901;
        var candidates = new List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)> { (second, .8, "", "", null), (first, .8, "", "", null) };
        var selected = DiversityReranker.DeduplicateSeries(candidates, Captured);
        Assert.Equal(sameCapturedTitle ? 1 : 2, selected.Count);
        Assert.Equal(first.Id, selected[0].Item.Id);
        Assert.Equal("tv:0000000900", DiversityReranker.StableTitleKey(first, Captured(first)));
        first.ProviderIds["Tmdb"] = "999";
        second.ProviderIds["Tmdb"] = "999";
        Assert.Equal(selected.Select(item => item.Item.Id), DiversityReranker.DeduplicateSeries(candidates, Captured).Select(item => item.Item.Id));
    }

    [Fact]
    public void ExactMmrTieComparisonPreservesZeroAndInfinityWithoutMergingAdjacentValuesOrNaN()
    {
        var comparison = typeof(DiversityReranker).GetMethod("ExactNumericTie", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
        bool Tied(double first, double second) => Assert.IsType<bool>(comparison.Invoke(null, [first, second]));
        Assert.True(Tied(0, BitConverter.Int64BitsToDouble(long.MinValue)));
        Assert.True(Tied(double.PositiveInfinity, double.PositiveInfinity));
        Assert.True(Tied(double.NegativeInfinity, double.NegativeInfinity));
        Assert.False(Tied(1, Math.BitIncrement(1)));
        Assert.False(Tied(double.NaN, double.NaN));
        Assert.False(Tied(double.PositiveInfinity, double.NegativeInfinity));
    }

    [Fact]
    public void EqualScorePoolTruncationAndMmrAreIndependentOfInputPermutation()
    {
        var candidates = Enumerable.Range(1, 40).Select(index =>
            ((BaseItem)new Movie { Id = new Guid(index, 0, 0, new byte[8]), Name = index.ToString("D2", System.Globalization.CultureInfo.InvariantCulture), Genres = ["Drama"] }, .8, "same", "same", (string?)null)).ToList();
        var forward = DiversityReranker.ApplyDiversityReranking(candidates, 1, 42);
        candidates.Reverse();
        var reverse = DiversityReranker.ApplyDiversityReranking(candidates, 1, 42);
        Assert.Equal(forward.Select(row => row.Item.Id), reverse.Select(row => row.Item.Id));
        Assert.Equal(new Guid(1, 0, 0, new byte[8]), Assert.Single(forward).Item.Id);
    }

    [Fact]
    public void CanonicalTvCopiesDeduplicateWithoutCollapsingUnknownOrMovieNamespaces()
    {
        var first = new Series { Id = new Guid(1, 0, 0, new byte[8]), ProviderIds = new(StringComparer.OrdinalIgnoreCase) { ["Tmdb"] = "123" } };
        var duplicate = new Series { Id = new Guid(2, 0, 0, new byte[8]), ProviderIds = new(StringComparer.OrdinalIgnoreCase) { ["Tmdb"] = "123" } };
        var independent = new Series { Id = Guid.NewGuid() };
        var movie = new Movie { Id = Guid.NewGuid(), ProviderIds = new(StringComparer.OrdinalIgnoreCase) { ["Tmdb"] = "123" } };
        var candidates = new List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)> { (duplicate, .8, "", "", null), (first, .8, "", "", null), (independent, .8, "", "", null), (movie, .8, "", "", null) };
        var result = DiversityReranker.DeduplicateSeries(candidates);
        Assert.Equal(3, result.Count);
        Assert.Contains(result, row => row.Item.Id == first.Id);
        Assert.Contains(result, row => row.Item.Id == independent.Id);
        Assert.Contains(result, row => row.Item.Id == movie.Id);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CapturedVerifiedAliasUsesCanonicalTitleKeyBeforePoolTruncationAndMmr(bool reverse)
    {
        var alias = new Series { Id = new Guid(100, 0, 0, new byte[8]), Genres = ["Drama"], ProviderIds = new() { ["Imdb"] = "tt902" } };
        var canonical = new Series { Id = new Guid(200, 0, 0, new byte[8]), Genres = ["Drama"], ProviderIds = new() { ["Tmdb"] = "901" } };
        var candidates = new List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)> { (alias, .8, "", "", null), (canonical, .8, "", "", null) };
        if (reverse) candidates.Reverse();
        var metadata = new DiversityReranker.SelectionMetadata(Seed: 42, ProducerMetadata: item => new TitleMetadataSnapshot { TmdbId = item.Id == alias.Id ? 902 : 901, MediaType = "tv", ImdbId = item.Id == alias.Id ? "tt902" : null });
        var selected = DiversityReranker.ApplyDiversityWithMetadata(candidates, 1, metadata);
        Assert.Equal(canonical.Id, Assert.Single(selected).Item.Id);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(42)]
    public void ReservedExplorationPrefersAnUnexposedTitleWithoutChangingItsPrediction(int? seed)
    {
        var winner = new Movie { Id = Guid.NewGuid(), Genres = ["Drama"] };
        var repeated = new Movie { Id = Guid.NewGuid(), Genres = ["Drama"] };
        var fresh = new Movie { Id = Guid.NewGuid(), Genres = ["Drama"] };
        var candidates = new List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)>
        {
            (winner, .99, "winner", "genre", null), (repeated, .85, "repeat", "genre", null), (fresh, .80, "fresh", "genre", null)
        };
        var selected = DiversityReranker.ApplyDiversityWithMetadata(candidates, 2, new DiversityReranker.SelectionMetadata(
            Seed: seed, ExposurePenalties: new Dictionary<Guid, double> { [repeated.Id] = .30 }));
        Assert.Equal(new[] { winner.Id, fresh.Id }, selected.Select(entry => entry.Item.Id));
        Assert.Equal(.99, selected[0].Score);
        Assert.Equal(.80, selected[1].Score);
        Assert.Equal(new[] { .99, .85, .80 }, candidates.Select(entry => entry.Score));
    }

    [Fact]
    public void PublicationPenaltyRotatesComparableMatchesAndAllowsAMildReturnWithoutChangingModelScores()
    {
        var previous = new Movie { Id = Guid.NewGuid(), Genres = ["Action"] };
        var fresh = new Movie { Id = Guid.NewGuid(), Genres = ["Action"] };
        var candidates = new List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)>
        {
            (previous, .90, "unchanged prediction", "genre", null), (fresh, .84, "unchanged prediction", "genre", null)
        };
        var supported = new HashSet<Guid> { previous.Id, fresh.Id };
        var recent = DiversityReranker.ApplyDiversityWithMetadata(candidates, 1, new DiversityReranker.SelectionMetadata(Seed: 1, ContentSupported: supported,
            ExposurePenalties: new Dictionary<Guid, double> { [previous.Id] = .30 }));
        Assert.Equal(fresh.Id, Assert.Single(recent).Item.Id);
        var returning = DiversityReranker.ApplyDiversityWithMetadata(candidates, 1, new DiversityReranker.SelectionMetadata(Seed: 1, ContentSupported: supported,
            ExposurePenalties: new Dictionary<Guid, double> { [previous.Id] = .05 }));
        Assert.Equal(previous.Id, Assert.Single(returning).Item.Id);
        Assert.Equal(.90, returning[0].Score);
        Assert.Equal(.90, candidates[0].Score);
        Assert.Equal(.84, candidates[1].Score);
    }

    [Fact]
    public void RepeatUtilityCannotForceAnUnsupportedReplacementOrEmptyASmallSuitableLibrary()
    {
        var supported = new Movie { Id = Guid.NewGuid(), Genres = ["Action"] };
        var unsupported = new Movie { Id = Guid.NewGuid(), Genres = ["Family"] };
        var candidates = new List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)>
        {
            (supported, .9, string.Empty, string.Empty, null), (unsupported, 1, string.Empty, string.Empty, null)
        };
        var metadata = new DiversityReranker.SelectionMetadata(ContentSupported: new HashSet<Guid> { supported.Id }, ExposurePenalties: new Dictionary<Guid, double> { [supported.Id] = .30 });
        Assert.Equal(supported.Id, Assert.Single(DiversityReranker.ApplyDiversityWithMetadata(candidates, 1, metadata)).Item.Id);
        Assert.Equal(2, DiversityReranker.ApplyDiversityWithMetadata(candidates, 3, metadata).Count);
    }

    [Theory]
    [InlineData(double.NaN)]
    [InlineData(double.PositiveInfinity)]
    [InlineData(-1)]
    public void InvalidExposureUtilityCannotCorruptAValidPrediction(double invalid)
    {
        var stronger = new Movie { Id = Guid.NewGuid() };
        var weaker = new Movie { Id = Guid.NewGuid() };
        var item = invalid < 0 ? weaker : stronger;
        var candidates = new List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)>
        {
            (stronger, .9, string.Empty, string.Empty, null), (weaker, .8, string.Empty, string.Empty, null)
        };
        var selected = DiversityReranker.ApplyDiversityWithMetadata(candidates, 1, new DiversityReranker.SelectionMetadata(ExposurePenalties: new Dictionary<Guid, double> { [item.Id] = invalid }));
        Assert.Equal(stronger.Id, Assert.Single(selected).Item.Id);
        Assert.Equal(.9, Assert.Single(selected).Score);
    }

    [Theory]
    [InlineData(19, true)]
    [InlineData(20, false)]
    [InlineData(600, false)]
    public void LowCurrentScoresCannotBeForcedByInterestLanesOrExplorationUnlessSuitableAlternativesAreInsufficient(int suitableCount, bool offered)
    {
        var unchosen = new Movie { Id = Guid.NewGuid(), Genres = ["Drama"] };
        var candidates = Enumerable.Range(0, suitableCount).Select(index => ((BaseItem)new Movie { Id = Guid.NewGuid(), Genres = ["Drama"] }, .9, string.Empty, string.Empty, (string?)null)).ToList();
        candidates.Add((unchosen, .01, "unchanged prediction", "unchanged key", null));
        var supported = new HashSet<Guid> { unchosen.Id };
        var lanes = new Dictionary<Guid, Guid> { [unchosen.Id] = Guid.NewGuid() };
        foreach (var seed in Enumerable.Range(1, 3))
        {
            var selected = DiversityReranker.ApplyDiversityReranking(candidates, 20, seed, supported, lanes, retainedInterests: supported);
            Assert.Equal(20, selected.Count);
            Assert.Equal(offered, selected.Any(item => item.Item.Id == unchosen.Id));
        }

        Assert.Equal(.01, candidates[^1].Item2);
        candidates[^1] = (unchosen, .95, "new model assessment", "unchanged key", null);
        Assert.Contains(DiversityReranker.ApplyDiversityReranking(candidates, 20, 4, supported, lanes), item => item.Item.Id == unchosen.Id);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(42)]
    public void ExplorationStaysInsideAvailableEvidencedInterestsRatherThanPickingUnrelatedAction(int? seed)
    {
        var candidates = BuildLinearlyDecreasingCandidates(200);
        var supported = candidates.Take(20).Select(candidate => candidate.Item.Id).ToHashSet();
        var scores = candidates.ToDictionary(candidate => candidate.Item.Id, candidate => candidate.Score);
        var selected = DiversityReranker.ApplyDiversityReranking(candidates, 20, seed, supported);
        Assert.Equal(20, selected.Count);
        Assert.All(selected, candidate => Assert.Contains(candidate.Item.Id, supported));
        Assert.All(selected, candidate => Assert.Equal(scores[candidate.Item.Id], candidate.Score));
    }

    [Fact]
    public void SupportedExplorationStillPreservesAnActualOlderMinorityInterest()
    {
        var candidates = BuildLinearlyDecreasingCandidates(200);
        var supported = candidates.Take(20).Select(candidate => candidate.Item.Id).ToHashSet();
        var retained = new HashSet<Guid> { candidates[60].Item.Id };
        var selected = DiversityReranker.ApplyDiversityReranking(candidates, 20, 42, supported, retainedInterests: retained);
        Assert.Equal(20, selected.Count);
        Assert.Single(selected, candidate => retained.Contains(candidate.Item.Id));
        Assert.Equal(19, selected.Count(candidate => supported.Contains(candidate.Item.Id)));
    }

    [Theory]
    [InlineData(null, 18)]
    [InlineData(42, 18)]
    [InlineData(null, 19)]
    [InlineData(42, 19)]
    public void ScarceSupportedTitlesAreUsedBeforeGenericBackfill(int? seed, int supportedCount)
    {
        var candidates = BuildLinearlyDecreasingCandidates(200);
        var supported = candidates.Take(supportedCount).Select(candidate => candidate.Item.Id).ToHashSet();
        var selected = DiversityReranker.ApplyDiversityReranking(candidates, 20, seed, supported);
        Assert.Equal(20, selected.Count);
        Assert.Equal(supportedCount, selected.Count(candidate => supported.Contains(candidate.Item.Id)));
        Assert.Equal(20 - supportedCount, selected.Count(candidate => !supported.Contains(candidate.Item.Id)));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(42)]
    public void SupportedExplorationStillRespectsTheCurrentModelsLowScores(int? seed)
    {
        var candidates = BuildLinearlyDecreasingCandidates(200);
        var lowScoring = candidates.TakeLast(2).Select(candidate => candidate.Item.Id).ToHashSet();
        var selected = DiversityReranker.ApplyDiversityReranking(candidates, 20, seed, lowScoring);
        Assert.Equal(20, selected.Count);
        Assert.DoesNotContain(selected, candidate => lowScoring.Contains(candidate.Item.Id));
    }

    [Fact]
    public void ApplyDiversityReranking_EmptyList_ReturnsEmpty()
    {
        var result = DiversityReranker.ApplyDiversityReranking(
            new List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)>(),
            5);
        Assert.Empty(result);
    }

    [Fact]
    public void ApplyDiversityReranking_ZeroCount_ReturnsEmpty()
    {
        // Use a non-empty candidate list so we actually exercise the count <= 0 guard. With an empty list the method would return empty regardless of the guard, which means removing the guard could regress silently.
        var candidates = new List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)>
        {
            (null!, 1.0, string.Empty, string.Empty, null)
        };

        var result = DiversityReranker.ApplyDiversityReranking(candidates, 0);

        Assert.Empty(result);
    }

    [Fact]
    public void CoherentInterestOutsideTheGenericMmrWindowCannotBeBuriedByPopularity()
    {
        var candidates = BuildLinearlyDecreasingCandidates(353);
        var target = candidates[147];
        var supported = new HashSet<Guid> { target.Item.Id };
        var selected = DiversityReranker.ApplyDiversityReranking(candidates, 20, seed: 42, contentSupported: supported);
        Assert.Contains(selected, candidate => candidate.Item.Id == target.Item.Id);
        Assert.Equal(target.Score, selected.Single(candidate => candidate.Item.Id == target.Item.Id).Score);
    }

    [Fact]
    public void RepeatedCandidatesForOneTasteCannotSuppressASmallerEvidencedInterest()
    {
        var candidates = BuildLinearlyDecreasingCandidates(200);
        // The minority lane must remain represented when the current model still
        // finds it suitable, not by forcing an almost-zero prediction into the list.
        candidates[^1] = (candidates[^1].Item, EngineConstants.MinimumPersonalSelectionScore, candidates[^1].Reason, candidates[^1].ReasonKey, candidates[^1].RelatedItem);
        var firstInterest = Guid.NewGuid();
        var secondInterest = Guid.NewGuid();
        var lanes = candidates.ToDictionary(candidate => candidate.Item.Id, _ => firstInterest);
        lanes[candidates[^1].Item.Id] = secondInterest;
        var supported = candidates.Select(candidate => candidate.Item.Id).ToHashSet();
        var selected = DiversityReranker.ApplyDiversityReranking(candidates, 10, seed: 42, contentSupported: supported, tasteLanes: lanes);
        Assert.Equal(secondInterest, lanes[selected[1].Item.Id]);
        Assert.Equal(10, selected.Count);
        Assert.Equal(candidates[^1].Score, selected[1].Score);
    }

    [Fact]
    public void WideSupportedPoolAndExplorationBandCannotDuplicateSelectedOrRemainingTitles()
    {
        var candidates = BuildLinearlyDecreasingCandidates(200);
        var supported = candidates.Skip(100).Take(40).Select(candidate => candidate.Item.Id).ToHashSet();
        var selected = DiversityReranker.ApplyDiversityReranking(candidates, 20, seed: 42, contentSupported: supported);
        Assert.Equal(20, selected.Count);
        Assert.Equal(20, selected.Select(candidate => candidate.Item.Id).Distinct().Count());
        Assert.All(selected, candidate => Assert.Equal(candidates.Single(original => original.Item.Id == candidate.Item.Id).Score, candidate.Score));
    }

    [Theory]
    [InlineData(2, 3, true)]
    [InlineData(200, 20, true)]
    [InlineData(200, 20, false)]
    public void DuplicateSupportedIdsCannotConsumeAnotherMmrOrSmallListSlot(int pool, int count, bool supported)
    {
        var candidates = BuildLinearlyDecreasingCandidates(pool);
        var original = candidates[0];
        candidates[1].Item.Id = original.Item.Id;
        var selected = DiversityReranker.ApplyDiversityReranking(candidates, count, seed: 42,
            contentSupported: supported ? new HashSet<Guid> { original.Item.Id } : null);
        Assert.Equal(Math.Min(pool - 1, count), selected.Count);
        Assert.Equal(selected.Count, selected.Select(candidate => candidate.Item.Id).Distinct().Count());
        Assert.Equal(original.Score, Assert.Single(selected, candidate => candidate.Item.Id == original.Item.Id).Score);
    }

    [Fact]
    public void ExplorationNeverReplacesTheBestEntryOfAnIdWithItsLowerRankedDuplicate()
    {
        var candidates = BuildLinearlyDecreasingCandidates(40);
        var best = candidates[1];
        // Force the sole exploration identity to have both a best MMR-pool row
        // and lower-ranked wide-band duplicates. No probabilistic seed search can
        // pass without actually exercising the duplicate's selection.
        for (var index = 2; index < candidates.Count; index++)
        {
            candidates[index].Item.Id = best.Item.Id;
        }

        var selected = DiversityReranker.ApplyDiversityReranking(candidates, 2, 42, new HashSet<Guid> { candidates[0].Item.Id });
        Assert.Equal(best.Score, Assert.Single(selected, candidate => candidate.Item.Id == best.Item.Id).Score);
    }

    [Fact]
    public void ExplorationDoesNotRepeatASelectedLibraryIdFromEitherLeftoverPool()
    {
        var candidates = BuildLinearlyDecreasingCandidates(200);
        candidates[99].Item.Id = candidates[0].Item.Id;
        candidates[199].Item.Id = candidates[0].Item.Id;
        var selected = DiversityReranker.ApplyDiversityReranking(candidates, 20, seed: 42);
        Assert.Equal(20, selected.Count);
        Assert.Single(selected, candidate => candidate.Item.Id == candidates[0].Item.Id);
        Assert.Equal(20, selected.Select(candidate => candidate.Item.Id).Distinct().Count());
    }

    [Fact]
    public void ApplyDiversityReranking_SameSeed_ProducesIdenticalSelection()
    {
        // Build a large candidate list so exploration slots are actually filled from the widened pool. With 400 candidates and count=20 the exploration band spans ranks 100..400, which is more than enough for the seeded RNG to matter.
        var candidates = BuildLinearlyDecreasingCandidates(400);
        const int count = 20;
        const int seed = 12345;

        var runA = DiversityReranker.ApplyDiversityReranking(candidates, count, seed);
        var runB = DiversityReranker.ApplyDiversityReranking(candidates, count, seed);

        Assert.Equal(runA.Count, runB.Count);
        for (var i = 0; i < runA.Count; i++)
        {
            Assert.Equal(runA[i].Item.Id, runB[i].Item.Id);
        }
    }

    [Fact]
    public void ApplyDiversityReranking_DifferentSeeds_ProduceDifferentTails()
    {
        // Two distinct seeds should sample different exploration picks even though the MMR head is deterministic.
        var candidates = BuildLinearlyDecreasingCandidates(400);
        const int count = 20;

        var runA = DiversityReranker.ApplyDiversityReranking(candidates, count, seed: 1);
        var runB = DiversityReranker.ApplyDiversityReranking(candidates, count, seed: 2);

        var tailA = runA.TakeLast(EngineConstants.ExplorationSlotCount).Select(x => x.Item.Id).ToList();
        var tailB = runB.TakeLast(EngineConstants.ExplorationSlotCount).Select(x => x.Item.Id).ToList();

        // Highly unlikely to collide on both seeds; a single mismatch is enough for divergence.
        Assert.NotEqual(tailA, tailB);
    }

    [Fact]
    public void ApplyDiversityReranking_ExplorationCanSelectFromWidenedBand()
    {
        // Build 400 candidates; MMR pool = top 100 (count*5), exploration band = ranks 100..400. Run enough deterministic seeds to statistically hit the widened band.
        var candidates = BuildLinearlyDecreasingCandidates(400);
        const int count = 20;
        // Reference the shared constant so any future retune touches a single line.
        var mmrPoolSize = count * DiversityReranker.MmrPoolFactor;

        var reachedWidenedBand = false;
        for (var seed = 0; seed < 40 && !reachedWidenedBand; seed++)
        {
            var result = DiversityReranker.ApplyDiversityReranking(candidates, count, seed);
            foreach (var (item, _, _, _, _) in result)
            {
                var rank = candidates.FindIndex(c => c.Item.Id == item.Id);
                if (rank >= mmrPoolSize)
                {
                    reachedWidenedBand = true;
                    break;
                }
            }
        }

        Assert.True(reachedWidenedBand,
            "Exploration must be able to reach picks from the widened band (rank ≥ count·5).");
    }

    [Fact]
    public void ApplyDiversityReranking_NullSeed_UsesRandomSharedFallback()
    {
        // Locks in the documented "opt-in to non-deterministic exploration" fallback: when the caller passes seed=null (the default), the method must still return a valid, complete recommendation list rather than throwing.
        var candidates = BuildLinearlyDecreasingCandidates(400);
        const int count = 20;

        var runA = DiversityReranker.ApplyDiversityReranking(candidates, count);
        var runB = DiversityReranker.ApplyDiversityReranking(candidates, count);

        Assert.Equal(count, runA.Count);
        Assert.Equal(count, runB.Count);
        Assert.Equal(runA.Count, runA.Select(x => x.Item.Id).Distinct().Count());
        Assert.Equal(runB.Count, runB.Select(x => x.Item.Id).Distinct().Count());
    }

    [Fact]
    public void ApplyDiversityReranking_ExplorationPoolExcludesMmrPicks()
    {
        // Distinct-Item invariant: no BaseItem may appear twice in the result. Previously the MMR leftover fallback could theoretically re-pick an already selected item; the guard uses an explicit mmrSelectedIds set.
        var candidates = BuildLinearlyDecreasingCandidates(400);
        const int count = 20;

        for (var seed = 0; seed < 5; seed++)
        {
            var result = DiversityReranker.ApplyDiversityReranking(candidates, count, seed);
            var distinct = result.Select(r => r.Item.Id).Distinct().Count();
            Assert.Equal(result.Count, distinct);
        }
    }

    [Fact]
    public void ApplyDiversityReranking_NaNScores_TerminatesWithValidPicks()
    {
        // NaN relevance poisons every MMR comparison, so the greedy loop bails
        // immediately; the exploration band still fills the requested count.
        var candidates = new List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)>();
        for (var i = 0; i < 10; i++)
        {
            candidates.Add((new Movie { Id = Guid.NewGuid(), Name = "N" + i }, double.NaN, string.Empty, string.Empty, null));
        }

        var result = DiversityReranker.ApplyDiversityReranking(candidates, 5, seed: 42);

        Assert.Equal(5, result.Count);
        Assert.Equal(5, result.Select(r => r.Item.Id).Distinct().Count());
    }

    [Fact]
    public void ApplyDiversityReranking_CandidatesLessThanOrEqualToCount_ReturnsAllSortedByScore()
    {
        // When there are fewer candidates than requested, the method must skip MMR entirely and just return everything sorted by score DESC.
        var candidates = new List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)>
        {
            (new Movie { Id = Guid.NewGuid(), Name = "A" }, 0.3, string.Empty, string.Empty, null),
            (new Movie { Id = Guid.NewGuid(), Name = "B" }, 0.9, string.Empty, string.Empty, null),
            (new Movie { Id = Guid.NewGuid(), Name = "C" }, 0.6, string.Empty, string.Empty, null)
        };

        var result = DiversityReranker.ApplyDiversityReranking(candidates, 10);

        Assert.Equal(3, result.Count);
        Assert.Equal(0.9, result[0].Score);
        Assert.Equal(0.6, result[1].Score);
        Assert.Equal(0.3, result[2].Score);
    }

    [Fact]
    public void ApplyDiversityReranking_CandidatesExactlyMatchCount_ReturnsSortedByScore()
    {
        // Boundary: candidates.Count == count triggers the same short-circuit.
        var candidates = new List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)>
        {
            (new Movie { Id = Guid.NewGuid() }, 0.1, string.Empty, string.Empty, null),
            (new Movie { Id = Guid.NewGuid() }, 0.5, string.Empty, string.Empty, null)
        };

        var result = DiversityReranker.ApplyDiversityReranking(candidates, 2);

        Assert.Equal(2, result.Count);
        Assert.Equal(0.5, result[0].Score);
        Assert.Equal(0.1, result[1].Score);
    }

    [Fact]
    public void ApplyDiversityReranking_NegativeCount_ReturnsEmpty()
    {
        var candidates = BuildLinearlyDecreasingCandidates(10);
        Assert.Empty(DiversityReranker.ApplyDiversityReranking(candidates, -3));
        Assert.Empty(DiversityReranker.ApplyDiversityReranking(candidates, int.MinValue));
    }

    [Fact]
    public void DeduplicateSeries_EmptyInput_ReturnsEmpty()
    {
        var result = DiversityReranker.DeduplicateSeries(
            new List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)>());
        Assert.Empty(result);
    }

    [Fact]
    public void DeduplicateSeries_MoviesArePassThrough()
    {
        // Movies (and non-series items) must never be deduplicated.
        var m1 = new Movie { Id = Guid.NewGuid(), Name = "M1" };
        var m2 = new Movie { Id = Guid.NewGuid(), Name = "M2" };
        var candidates = new List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)>
        {
            (m1, 0.9, string.Empty, string.Empty, null),
            (m2, 0.8, string.Empty, string.Empty, null)
        };

        var result = DiversityReranker.DeduplicateSeries(candidates);

        Assert.Equal(2, result.Count);
        Assert.Contains(result, r => r.Item.Id == m1.Id);
        Assert.Contains(result, r => r.Item.Id == m2.Id);
    }

    [Fact]
    public void DeduplicateSeries_KeepsHighestScoredEpisodePerSeries()
    {
        // If two episodes of the same series appear, only the highest-scored
        // episode may survive. Order-of-appearance MUST NOT matter (in-place replacement bug).
        var seriesId = Guid.NewGuid();
        var lowEpisode = new Episode { Id = Guid.NewGuid(), SeriesId = seriesId };
        var highEpisode = new Episode { Id = Guid.NewGuid(), SeriesId = seriesId };
        var candidates = new List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)>
        {
            (lowEpisode, 0.3, string.Empty, string.Empty, null),
            (highEpisode, 0.9, string.Empty, string.Empty, null)
        };

        var result = DiversityReranker.DeduplicateSeries(candidates);

        var resultItem = Assert.Single(result);
        Assert.Equal(highEpisode.Id, resultItem.Item.Id);
        Assert.Equal(0.9, resultItem.Score);
    }

    [Fact]
    public void DeduplicateSeries_KeepsHighestEvenWhenFirstIsHighest()
    {
        // Mirror of the previous test, but with the highest-scored episode listed first.
        // The dedup logic must be commutative with respect to input order.
        var seriesId = Guid.NewGuid();
        var high = new Episode { Id = Guid.NewGuid(), SeriesId = seriesId };
        var low = new Episode { Id = Guid.NewGuid(), SeriesId = seriesId };
        var candidates = new List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)>
        {
            (high, 0.9, string.Empty, string.Empty, null),
            (low, 0.3, string.Empty, string.Empty, null)
        };

        var result = DiversityReranker.DeduplicateSeries(candidates);

        var resultItem = Assert.Single(result);
        Assert.Equal(high.Id, resultItem.Item.Id);
    }

    [Fact]
    public void DeduplicateSeries_TieOnScore_KeepsStablePhysicalRepresentative()
    {
        var seriesId = Guid.NewGuid();
        var first = new Episode { Id = Guid.NewGuid(), SeriesId = seriesId };
        var second = new Episode { Id = Guid.NewGuid(), SeriesId = seriesId };
        var candidates = new List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)>
        {
            (first, 0.5, string.Empty, string.Empty, null),
            (second, 0.5, string.Empty, string.Empty, null)
        };

        var result = DiversityReranker.DeduplicateSeries(candidates);

        var resultItem = Assert.Single(result);
        Assert.Equal(first.Id.CompareTo(second.Id) < 0 ? first.Id : second.Id, resultItem.Item.Id);
        candidates.Reverse();
        Assert.Equal(resultItem.Item.Id, Assert.Single(DiversityReranker.DeduplicateSeries(candidates)).Item.Id);
    }

    [Fact]
    public void DeduplicateSeries_DifferentSeriesIdsAreKeptSeparately()
    {
        // Two episodes from different series must NOT be deduped against each other.
        var ep1 = new Episode { Id = Guid.NewGuid(), SeriesId = Guid.NewGuid() };
        var ep2 = new Episode { Id = Guid.NewGuid(), SeriesId = Guid.NewGuid() };
        var candidates = new List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)>
        {
            (ep1, 0.5, string.Empty, string.Empty, null),
            (ep2, 0.4, string.Empty, string.Empty, null)
        };

        var result = DiversityReranker.DeduplicateSeries(candidates);

        Assert.Equal(2, result.Count);
    }

    [Fact]
    public void DeduplicateSeries_EpisodeWithEmptySeriesIdIsTreatedAsUngrouped()
    {
        // An Episode.SeriesId == Guid.Empty may not be treated as "this series"
        // otherwise every orphan episode would collapse into a single result entry.
        var orphan1 = new Episode { Id = Guid.NewGuid(), SeriesId = Guid.Empty };
        var orphan2 = new Episode { Id = Guid.NewGuid(), SeriesId = Guid.Empty };
        var candidates = new List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)>
        {
            (orphan1, 0.5, string.Empty, string.Empty, null),
            (orphan2, 0.4, string.Empty, string.Empty, null)
        };

        var result = DiversityReranker.DeduplicateSeries(candidates);

        Assert.Equal(2, result.Count);
    }

    [Fact]
    public void DeduplicateSeries_SeasonUsesSeriesIdForGrouping()
    {
        // A Season and an Episode both belonging to the same series must
        // collapse to a single entry (the higher-scored one wins).
        var seriesId = Guid.NewGuid();
        var season = new Season { Id = Guid.NewGuid(), SeriesId = seriesId };
        var episode = new Episode { Id = Guid.NewGuid(), SeriesId = seriesId };
        var candidates = new List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)>
        {
            (season, 0.4, string.Empty, string.Empty, null),
            (episode, 0.7, string.Empty, string.Empty, null)
        };

        var result = DiversityReranker.DeduplicateSeries(candidates);

        var resultItem = Assert.Single(result);
        Assert.Equal(episode.Id, resultItem.Item.Id);
    }

    [Fact]
    public void DeduplicateSeries_SeriesUsesOwnIdForGrouping()
    {
        // A Series itself must group by its own Id, not require SeriesId (which is unset).
        var seriesId = Guid.NewGuid();
        var series = new Series { Id = seriesId };
        var episode = new Episode { Id = Guid.NewGuid(), SeriesId = seriesId };
        var candidates = new List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)>
        {
            (series, 0.9, string.Empty, string.Empty, null),
            (episode, 0.4, string.Empty, string.Empty, null)
        };

        var result = DiversityReranker.DeduplicateSeries(candidates);

        var resultItem = Assert.Single(result);
        Assert.Equal(series.Id, resultItem.Item.Id);
    }

    [Fact]
    public void DeduplicateSeries_SeriesWithEmptyIdIsTreatedAsUngrouped()
    {
        // Series.Id == Guid.Empty must not collapse all orphan series entries into one.
        var s1 = new Series { Id = Guid.Empty };
        var s2 = new Series { Id = Guid.Empty };
        var candidates = new List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)>
        {
            (s1, 0.5, string.Empty, string.Empty, null),
            (s2, 0.4, string.Empty, string.Empty, null)
        };

        var result = DiversityReranker.DeduplicateSeries(candidates);

        Assert.Equal(2, result.Count);
    }

    [Fact]
    public void DeduplicateSeries_MixedMoviesAndSeries_MoviesUntouchedSeriesDeduped()
    {
        var seriesId = Guid.NewGuid();
        var movie1 = new Movie { Id = Guid.NewGuid() };
        var movie2 = new Movie { Id = Guid.NewGuid() };
        var ep1 = new Episode { Id = Guid.NewGuid(), SeriesId = seriesId };
        var ep2 = new Episode { Id = Guid.NewGuid(), SeriesId = seriesId };

        var candidates = new List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)>
        {
            (movie1, 0.5, string.Empty, string.Empty, null),
            (ep1, 0.6, string.Empty, string.Empty, null),
            (movie2, 0.4, string.Empty, string.Empty, null),
            (ep2, 0.8, string.Empty, string.Empty, null)
        };

        var result = DiversityReranker.DeduplicateSeries(candidates);

        Assert.Equal(3, result.Count); // 2 movies + 1 winning episode
        Assert.Contains(result, r => r.Item.Id == movie1.Id);
        Assert.Contains(result, r => r.Item.Id == movie2.Id);
        Assert.Contains(result, r => r.Item.Id == ep2.Id);
        Assert.DoesNotContain(result, r => r.Item.Id == ep1.Id);
    }

    [Fact]
    public void DeduplicateSeries_PreservesReasonAndRelatedItemOfWinner()
    {
        // When replacing the loser with the winner, ALL tuple fields must be carried over (Reason, ReasonKey, RelatedItem) - not just the Score.
        var seriesId = Guid.NewGuid();
        var lowEp = new Episode { Id = Guid.NewGuid(), SeriesId = seriesId };
        var highEp = new Episode { Id = Guid.NewGuid(), SeriesId = seriesId };
        var candidates = new List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)>
        {
            (lowEp, 0.3, "loserReason", "loser.key", "loserRelated"),
            (highEp, 0.9, "winnerReason", "winner.key", "winnerRelated")
        };

        var result = DiversityReranker.DeduplicateSeries(candidates);

        var resultItem = Assert.Single(result);
        Assert.Equal("winnerReason", resultItem.Reason);
        Assert.Equal("winner.key", resultItem.ReasonKey);
        Assert.Equal("winnerRelated", resultItem.RelatedItem);
    }

    [Fact]
    public void ApplyDiversityReranking_GenreDuplicatesAreDiversifiedAgainstEachOther()
    {
        // Two genre clusters, cluster A ({Action,SciFi}) scoring highest. Pure relevance would stack the two top A items back-to-back; MMR must instead demote the near-duplicate A item so a disjoint-genre B item ({Comedy}) surfaces second.
        var candidates = new List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)>();
        var score = 1.0;
        var clusterAGenres = new[] { "Action", "SciFi" };
        var clusterBGenres = new[] { "Comedy" };

        // Cluster A occupies the top 20 scores; cluster B the next 20. Both clusters have
        // enough members to fill the 18 MMR slots, so the second pick is a real choice.
        for (var i = 0; i < 20; i++)
        {
            candidates.Add((BuildItem(clusterAGenres, [], null, score), score, string.Empty, string.Empty, null));
            score -= 0.01;
        }

        for (var i = 0; i < 20; i++)
        {
            candidates.Add((BuildItem(clusterBGenres, [], null, score), score, string.Empty, string.Empty, null));
            score -= 0.01;
        }

        var result = DiversityReranker.ApplyDiversityReranking(candidates, 20, seed: 42);

        var firstGenres = new HashSet<string>(result[0].Item.Genres, StringComparer.OrdinalIgnoreCase);
        var secondGenres = new HashSet<string>(result[1].Item.Genres, StringComparer.OrdinalIgnoreCase);

        // Top slot is always the single highest-relevance item (a cluster-A item).
        Assert.True(firstGenres.SetEquals(clusterAGenres));
        // MMR must not place the 2nd cluster-A near-duplicate second: 0.7*rel_B beats
        // 0.7*rel_A2 - 0.3*1.0, so the second pick is a genre-disjoint cluster-B item.
        Assert.Empty(secondGenres.Intersect(firstGenres));
    }

    [Theory]
    [InlineData(null)]
    [InlineData(.2)]
    public void FindBestMmrIndex_EmptySelection_DoesNotAllocatePerCandidate(double? targetSeriesShare)
    {
        var method = typeof(DiversityReranker).GetMethod(
            "FindBestMmrIndex", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Static);
        var cacheType = typeof(DiversityReranker).GetNestedType("SimilarityCache", System.Reflection.BindingFlags.NonPublic);
        Assert.NotNull(method);
        Assert.NotNull(cacheType);
        var cache = Activator.CreateInstance(cacheType!, nonPublic: true);
        var selected = BuildLinearlyDecreasingCandidates(0);
        var small = new object?[] { BuildLinearlyDecreasingCandidates(20), selected, cache, targetSeriesShare };
        var large = new object?[] { BuildLinearlyDecreasingCandidates(500), selected, cache, targetSeriesShare };

        // Warm reflection/JIT outside the measurement; only candidate-count-dependent allocation matters.
        for (var i = 0; i < 20; i++)
        {
            method!.Invoke(null, small);
            method.Invoke(null, large);
        }

        var beforeSmall = GC.GetAllocatedBytesForCurrentThread();
        var smallResult = method!.Invoke(null, small);
        var smallBytes = GC.GetAllocatedBytesForCurrentThread() - beforeSmall;
        var beforeLarge = GC.GetAllocatedBytesForCurrentThread();
        var largeResult = method.Invoke(null, large);
        var largeBytes = GC.GetAllocatedBytesForCurrentThread() - beforeLarge;

        Assert.Equal(0, Assert.IsType<int>(smallResult));
        Assert.Equal(0, Assert.IsType<int>(largeResult));
        Assert.True(largeBytes <= smallBytes + 1024,
            $"MMR allocated more with 500 candidates: {largeBytes} bytes versus {smallBytes} bytes for 20.");
    }

    [Fact]
    public void ApplyDiversityReranking_500Candidates100Results_PreservesUniqueSeededOrdering()
    {
        var candidates = BuildLinearlyDecreasingCandidates(500);

        var first = DiversityReranker.ApplyDiversityReranking(candidates, 100, seed: 42);
        var second = DiversityReranker.ApplyDiversityReranking(candidates, 100, seed: 42);

        Assert.Equal(100, first.Count);
        Assert.Equal(100, first.Select(item => item.Item.Id).Distinct().Count());
        Assert.Equal(first.Select(item => item.Item.Id), second.Select(item => item.Item.Id));
        Assert.Same(candidates[0].Item, first[0].Item);
    }

    [Fact]
    public void ApplyDiversityReranking_StudioIsAnIndependentDiversityAxis()
    {
        // Identical genre everywhere ({Action}) so genre similarity is constant; the only thing MMR can vary is studio.
        var candidates = new List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)>();
        var score = 1.0;
        var sharedGenre = new[] { "Action" };

        for (var i = 0; i < 20; i++)
        {
            candidates.Add((BuildItem(sharedGenre, ["StudioA"], null, score), score, string.Empty, string.Empty, null));
            score -= 0.01;
        }

        for (var i = 0; i < 20; i++)
        {
            candidates.Add((BuildItem(sharedGenre, ["StudioB"], null, score), score, string.Empty, string.Empty, null));
            score -= 0.01;
        }

        var result = DiversityReranker.ApplyDiversityWithMetadata(candidates, 20, new DiversityReranker.SelectionMetadata(Seed: 42, ProducerMetadata: item => Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures.TestMockFactory.CreateProducerMetadata(item.Studios[0] == "StudioA" ? 1 : 2, item.Studios[0])));

        // Only assert on the MMR head (first mmrSlotCount picks) so exploration randomness cannot
        // influence the result. mmrSlotCount = count - explorationSlots.
        var explorationSlots = Math.Min(
            EngineConstants.ExplorationSlotCount,
            Math.Min(Math.Max(1, 20 / EngineConstants.ExplorationSlotDivisor), 19));
        var mmrSlotCount = 20 - explorationSlots;

        var distinctStudios = result
            .Take(mmrSlotCount)
            .SelectMany(r => r.Item.Studios)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

        // A genre-only similarity would exhaust studio A first; studio diversification means both
        // studio groups must be represented in the MMR head.
        Assert.True(distinctStudios >= 2);
    }

    [Fact]
    public void ApplyDiversityReranking_YearOnlyMetadataIsAWeakDiversitySignal()
    {
        // No genres, no studios, only ProductionYear. Two tight year clusters (1995 vs 2020) with the highest relevance in 1995.
        var candidates = new List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)>();
        var score = 1.0;

        for (var i = 0; i < 20; i++)
        {
            candidates.Add((BuildItem([], [], 1995, score), score, string.Empty, string.Empty, null));
            score -= 0.01;
        }

        for (var i = 0; i < 20; i++)
        {
            candidates.Add((BuildItem([], [], 2020, score), score, string.Empty, string.Empty, null));
            score -= 0.01;
        }

        var result = DiversityReranker.ApplyDiversityReranking(candidates, 20, seed: 42);

        // The two highest-relevance items are both 1995; the weak year-only penalty (0.06 for a same-year pair) cannot overcome the 0.7*0.01 relevance gap to a 2020 item, so year did not reorder them.
        Assert.Equal(1995, result[0].Item.ProductionYear);
        Assert.Equal(1995, result[1].Item.ProductionYear);
    }

    /// <summary>
    ///     Builds a single Movie candidate carrying the given genre/studio/year metadata. The only needs to be unique per item; it is unused beyond guaranteeing a fresh Guid, so callers pass the score for readability.
    /// </summary>
    private static Movie BuildItem(string[] genres, string[] studios, int? year, double idSeed)
    {
        _ = idSeed;
        return new Movie
        {
            Id = Guid.NewGuid(),
            Genres = genres,
            Studios = studios,
            ProductionYear = year
        };
    }

    /// <summary>
    ///     Builds a linearly decreasing candidate list of the requested length. Each item is a Movie with a unique Guid and a distinct decreasing score, which keeps the MMR ordering deterministic and stable across test runs.
    /// </summary>
    private static List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)>
        BuildLinearlyDecreasingCandidates(int size)
    {
        var list = new List<(BaseItem Item, double Score, string Reason, string ReasonKey, string? RelatedItem)>(size);
        for (var i = 0; i < size; i++)
        {
            var movie = new Movie
            {
                Id = Guid.NewGuid(),
                Name = $"Movie {i}"
            };
            list.Add((movie, 1.0 - (i / (double)size), string.Empty, string.Empty, null));
        }

        return list;
    }
}
