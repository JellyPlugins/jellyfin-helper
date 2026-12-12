using System.Collections.ObjectModel;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.JellyfinHelper.Configuration;
using Jellyfin.Plugin.JellyfinHelper.Services.ConfigAccess;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using Microsoft.Extensions.Logging;
using Moq;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures;

/// <summary>Shared synthetic acceptance inputs for the test suite and the unchanged before/after probe.</summary>
internal static class RecommendationPrecisionScenarios
{
    private static readonly string[] AnimeGenres = ["Animation", "Action", "Adventure"];
    private static readonly string[] AnimeTags = ["anime", "shounen", "fight", "tournament"];
    private static readonly string[] FilmGenres = ["Drama", "Crime"];
    private static readonly string[] FilmTags = ["live action", "courtroom", "justice"];
    private static readonly string[] ChildrenGenres = ["Animation", "Family", "Kids"];
    private static readonly string[] ChildrenTags = ["western animation", "preschool", "dog", "rescue mission"];

    internal static Measurement Run(string scenario, bool batch, bool reverse, DateTime reference, CancellationToken cancellationToken)
    {
        var input = Build(scenario, reference);
        var watchHistory = new Mock<IWatchHistoryService>();
        watchHistory.Setup(service => service.GetUserWatchProfile(input.Profile.UserId)).Returns(input.Profile);
        watchHistory.Setup(service => service.GetAllUserWatchProfiles()).Returns(new Collection<UserWatchProfile> { input.Profile });
        watchHistory.Setup(service => service.GetAllUserIds()).Returns([input.Profile.UserId]);
        watchHistory.Setup(service => service.GetUserParentalPolicy(input.Profile.UserId)).Returns((true, input.Profile.MaxParentalRating));
        watchHistory.Setup(service => service.GetCurrentAccessibleItemIds(input.Profile.UserId)).Returns(input.Profile.AccessibleItemIds ?? input.Candidates.Select(item => item.Id).ToHashSet());
        var library = new Mock<ILibraryManager>();
        library.Setup(service => service.GetVirtualFolders()).Returns([]);
        library.Setup(service => service.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => Items(input, query, reverse));
        var configuration = new Mock<IPluginConfigurationService>();
        configuration.Setup(service => service.GetConfiguration()).Returns(new PluginConfiguration());
        var heuristic = new HeuristicScoringStrategy(genrePenaltyFloor: 1);
        using var global = new EnsembleScoringStrategy(new LearnedScoringStrategy(), heuristic);
        var registry = new Mock<IPerUserEnsembleRegistry>();
        registry.Setup(service => service.GetScoringStrategyForUser(It.IsAny<Guid>())).Returns(heuristic);
        registry.SetupGet(service => service.GlobalEnsemble).Returns(global);
        var selector = new Mock<IStrategySelector>();
        selector.Setup(service => service.GetCohortName(It.IsAny<Guid>())).Returns("control");
        var feedback = new Mock<IDiscoveryFeedbackStore>();
        feedback.Setup(service => service.LoadAll()).Returns([]);
        using var engine = new RecommendationEngine((watchHistory.Object, library.Object, null, null), (heuristic, selector.Object, registry.Object), (configuration.Object, feedback.Object), Mock.Of<IPluginLogService>(), Mock.Of<ILogger<RecommendationEngine>>());
        var result = batch ? engine.GetAllRecommendations(input.Maximum, cancellationToken).Single() : engine.GetRecommendations(input.Profile.UserId, input.Maximum, cancellationToken)!;
        return Measure(scenario, result, input);
    }

    private static Measurement Measure(string scenario, RecommendationResult result, Input input)
    {
        var selected = result.Recommendations.ToArray();
        return new Measurement(scenario, selected.Length, selected.Count(item => input.Interest.Contains(item.ItemId)),
            selected.Count(item => input.Children.Contains(item.ItemId)), selected.Count(item => item.ItemType == "Series"),
            selected.Any(item => input.Anime.Contains(item.ItemId)), selected.Any(item => input.Films.Contains(item.ItemId)),
            selected.Select(item => item.ItemId).ToArray(), selected.Select(item => item.Score).ToArray());
    }

    private static BaseItem[] Items(Input input, InternalItemsQuery query, bool reverse)
    {
        BaseItem[] items = [];
        if (query.IncludeItemTypes?.Contains(BaseItemKind.Movie) == true) items = input.Candidates.OfType<Movie>().Cast<BaseItem>().ToArray();
        if (query.IncludeItemTypes?.Contains(BaseItemKind.Series) == true) items = input.Candidates.OfType<Series>().Cast<BaseItem>().ToArray();
        if (query.IncludeItemTypes?.Contains(BaseItemKind.Episode) == true) items = input.Episodes;
        return reverse ? items.Reverse().ToArray() : items;
    }

    private static Input Build(string scenario, DateTime reference)
    {
        var input = new Input(new UserWatchProfile { UserId = Id(9000) });
        switch (scenario)
        {
            case "anime":
                AddHistory(input, 1, 12, AnimeGenres, AnimeTags, reference);
                AddCandidates(input, 100, 20, AnimeGenres, AnimeTags, 7, reference, input.Anime);
                AddCandidates(input, 200, 30, ["Animation", "Romance"], ["anime", "first love", "high school"], 10, reference);
                input.Interest.UnionWith(input.Anime);
                break;
            case "children":
                input.Profile.MaxParentalRating = 6;
                AddHistory(input, 1, 12, ChildrenGenres, ChildrenTags, reference);
                AddCandidates(input, 100, 20, ChildrenGenres, ChildrenTags, 7, reference, input.Children);
                AddCandidates(input, 200, 30, FilmGenres, FilmTags, 10, reference, age: 18);
                input.Interest.UnionWith(input.Children);
                break;
            case "mixed":
                AddHistory(input, 1, 8, AnimeGenres, AnimeTags, reference);
                AddHistory(input, 20, 8, FilmGenres, FilmTags, reference);
                AddCandidates(input, 100, 20, AnimeGenres, AnimeTags, 7, reference, input.Anime);
                AddCandidates(input, 200, 20, FilmGenres, FilmTags, 7, reference, input.Films);
                AddCandidates(input, 300, 30, ChildrenGenres, ChildrenTags, 10, reference, input.Children);
                input.Interest.UnionWith(input.Anime.Concat(input.Films));
                break;
            case "secondary-children":
                AddHistory(input, 1, 15, AnimeGenres, AnimeTags, reference);
                AddHistory(input, 20, 1, ["Animation", "Family"], ["western animation", "magic", "princess"], reference);
                AddCandidates(input, 100, 1, AnimeGenres, AnimeTags, 8, reference, input.Anime);
                AddCandidates(input, 200, 1, ["Animation", "Family"], ["western animation", "magic", "princess"], 8, reference, input.Children);
                input.Interest.UnionWith(input.Children);
                input.Maximum = 2;
                break;
            case "series-heavy":
                AddFormatHistory(input, 4, 36, reference);
                AddFormatCandidates(input, reference);
                break;
            case "movie-heavy":
                AddFormatHistory(input, 36, 4, reference);
                AddFormatCandidates(input, reference);
                break;
            default: throw new ArgumentOutOfRangeException(nameof(scenario));
        }

        return input;
    }

    private static void AddHistory(Input input, int start, int count, string[] genres, string[] tags, DateTime reference)
    {
        foreach (var id in Enumerable.Range(start, count)) input.Profile.WatchedItems.Add(new WatchedItemInfo
        {
            ItemId = Id(id), ItemType = "Movie", Played = true, LastPlayedDate = reference.AddDays(-2),
            RuntimeTicks = TimeSpan.TicksPerHour * 2, Genres = genres.ToArray(), Tags = tags.ToArray(), Year = 2020
        });
    }

    private static void AddCandidates(Input input, int start, int count, string[] genres, string[] tags, float rating, DateTime reference, HashSet<Guid>? lane = null, int age = 0)
    {
        foreach (var id in Enumerable.Range(start, count))
        {
            var item = new Movie { Id = Id(id), Name = "Synthetic title " + id, Path = $"/media/acceptance/{id}.mkv", Genres = genres.ToArray(), Tags = tags.ToArray(), CommunityRating = rating, ProductionYear = 2020, DateCreated = reference.AddYears(-1), InheritedParentalRatingValue = age, OfficialRating = "FSK " + age };
            input.Candidates.Add(item);
            lane?.Add(item.Id);
        }
    }

    private static void AddFormatHistory(Input input, int movies, int episodes, DateTime reference)
    {
        AddHistory(input, 1, movies, FilmGenres, FilmTags, reference);
        foreach (var index in Enumerable.Range(0, episodes)) input.Profile.WatchedItems.Add(new WatchedItemInfo
        {
            ItemId = Id(1000 + index), ItemType = "Episode", SeriesId = Id(2000 + (index / 4)),
            Played = true, LastPlayedDate = reference.AddDays(-2), RuntimeTicks = TimeSpan.TicksPerHour,
            Genres = FilmGenres.ToArray(), Tags = FilmTags.ToArray(), Year = 2020
        });
        input.Maximum = 20;
    }

    private static void AddFormatCandidates(Input input, DateTime reference)
    {
        AddCandidates(input, 100, 24, FilmGenres, FilmTags, 8, reference, input.Films);
        foreach (var id in Enumerable.Range(200, 24))
        {
            var series = new Series { Id = Id(id), Name = "Synthetic series " + id, Path = $"/media/acceptance/{id}", Genres = FilmGenres.ToArray(), Tags = FilmTags.ToArray(), CommunityRating = 8, ProductionYear = 2020, DateCreated = reference.AddYears(-1) };
            input.Candidates.Add(series);
            input.Episodes = [.. input.Episodes, new Episode { Id = Id(id + 10000), SeriesId = series.Id, Path = series.Path + "/episode.mkv" }];
        }
    }

    private static Guid Id(int id) => new(id, 0, 0, new byte[8]);

    internal sealed record Measurement(string Scenario, int Selected, int InterestMatches, int ChildrenSelected, int SeriesSelected, bool AnimeSelected, bool FilmSelected, Guid[] ItemIds, double[] Scores);

    private sealed record Input(UserWatchProfile Profile)
    {
        internal int Maximum { get; set; } = 12;
        internal List<BaseItem> Candidates { get; } = [];
        internal BaseItem[] Episodes { get; set; } = [];
        internal HashSet<Guid> Interest { get; } = [];
        internal HashSet<Guid> Anime { get; } = [];
        internal HashSet<Guid> Films { get; } = [];
        internal HashSet<Guid> Children { get; } = [];
    }
}
