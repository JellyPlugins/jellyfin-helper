using System;
using System.Collections.Generic;
using System.Linq;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;

/// <summary>Title-balanced company affinity; co-productions and physical copies cannot multiply one observed interest.</summary>
internal sealed class ProducerPreferenceProfile
{
    internal static readonly ProducerPreferenceProfile Empty = new([]);
    private static readonly ProducerPreferenceProfile Unknown = new([], complete: false);
    private readonly Entry[] _entries;
    private readonly double _weight;
    private readonly bool _complete;

    private ProducerPreferenceProfile(Entry[] entries, double weight = 0, bool complete = true)
    {
        _entries = entries;
        _weight = weight;
        _complete = complete;
    }

    internal static ProducerPreferenceProfile Create(UserWatchProfile profile, IReadOnlyDictionary<Guid, TitleMetadataSnapshot?>? metadata, DateTime referenceTimeUtc, DateTime? metadataCutoffUtc = null)
    {
        if (!(metadata?.Values.Any(value => value?.ProductionCompanies is { IsDefault: false }) ?? false)
            && !profile.WatchedItems.Any(row => row.TitleMetadata?.ProductionCompanies is { IsDefault: false }))
        {
            // Missing company fields cannot contribute or establish a nonmatch.
            // Do not rebuild every historical title merely to rediscover their absence.
            return profile.WatchedItems.Count == 0 ? Empty : Unknown;
        }

        var entries = new List<Entry>();
        var metadataBoundary = metadataCutoffUtc is { } cutoff && cutoff < referenceTimeUtc ? cutoff : referenceTimeUtc;
        var titles = TitleInterestEvidence.Create(profile, referenceTimeUtc).ToArray();
        var complete = true;
        foreach (var title in titles)
        {
            var observed = title.Rows.Select(row => ProducerEvidence.ForWatch(row, metadata, metadataBoundary, freshnessReferenceUtc: metadataCutoffUtc.HasValue ? referenceTimeUtc : null)).Where(keys => keys is not null).ToArray();
            complete &= observed.Length > 0;
            if (observed.Length > 0)
            {
                var titleMetadata = title.Rows.Select(row => ProducerEvidence.MetadataForWatch(row, metadata, metadataBoundary)).OfType<TitleMetadataSnapshot>().MaxBy(value => value.FetchedAtUtc);
                var genres = ContentDescriptor.GenreEvidence(title.Rows.SelectMany(row => row.Genres), titleMetadata);
                var descriptor = ContentDescriptor.Create(genres, title.Rows.SelectMany(row => row.Tags), titleMetadata);
                entries.Add(new Entry(observed.SelectMany(keys => keys!).ToHashSet(StringComparer.Ordinal), genres, title.Weight, descriptor));
            }
        }

        return new ProducerPreferenceProfile(entries.ToArray(), titles.Sum(title => title.Weight), complete);
    }

    internal double? Affinity(TitleMetadataSnapshot? candidate, DateTime referenceTimeUtc, IReadOnlyList<string>? genres = null, IEnumerable<string>? tags = null, DateTime? freshnessReferenceUtc = null)
    {
        if (candidate is null || ProducerEvidence.Keys(candidate, referenceTimeUtc, freshnessReferenceUtc) is not { } companies)
        {
            return null;
        }

        // One unit of uncommitted evidence keeps a single watched title from
        // asserting certainty. Each matching title contributes at most once.
        var allowed = candidate.At(referenceTimeUtc);
        var candidateGenres = ContentDescriptor.GenreEvidence(genres, allowed);
        var descriptor = ContentDescriptor.Create(candidateGenres, tags, allowed);
        var matched = _entries.Where(entry => entry.Companies.Overlaps(companies))
            .Sum(entry => entry.Weight * ContextMatch(entry.Genres, candidateGenres) * ContentDescriptor.ContextMatch(entry.Descriptor, descriptor));
        var score = Math.Clamp(matched / (1 + _weight), 0, 1);
        return score > 0 || companies.Count == 0 || _complete ? score : null;
    }

    private static double ContextMatch(HashSet<string> observed, HashSet<string> candidate)
        => observed.Count == 0 || candidate.Count == 0 ? 1 : SimilarityComputer.ComputeJaccardFromSets(observed, candidate);

    private sealed record Entry(HashSet<string> Companies, HashSet<string> Genres, double Weight, ContentDescriptor Descriptor);
}
