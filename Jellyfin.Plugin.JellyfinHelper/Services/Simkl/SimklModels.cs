using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Simkl;

#pragma warning disable SA1402, SA1649 // Justification: the SIMKL response types are small records read together.

/// <summary>The three title types SIMKL distinguishes.</summary>
public enum SimklType
{
    /// <summary>A movie.</summary>
    Movie,

    /// <summary>A TV show.</summary>
    Show,

    /// <summary>An anime title, series or movie.</summary>
    Anime,
}

/// <summary>How a SIMKL request ended.</summary>
public enum SimklOutcome
{
    /// <summary>The data was read.</summary>
    Ok,

    /// <summary>The cached copy is still current.</summary>
    NotModified,

    /// <summary>SIMKL rejected the token.</summary>
    Unauthorized,

    /// <summary>The user's or the app's daily allowance is used up.</summary>
    DailyLimit,

    /// <summary>The library is too big for one call and has to be split.</summary>
    TooLarge,

    /// <summary>Any other failure.</summary>
    Failed,
}

/// <summary>The outcome of one SIMKL request.</summary>
/// <typeparam name="T">The data type.</typeparam>
/// <param name="Outcome">How the request ended.</param>
/// <param name="Data">The data when <paramref name="Outcome"/> is <see cref="SimklOutcome.Ok"/>.</param>
/// <param name="RetryAfter">How long SIMKL or the shared cooldown asks to wait, when known.</param>
/// <param name="ETag">The entity tag of a trending file.</param>
public sealed record SimklResult<T>(SimklOutcome Outcome, T? Data = default, TimeSpan? RetryAfter = null, string? ETag = null);

/// <summary>The ids of a title. A missing or invalid value is 0 or null.</summary>
/// <param name="Simkl">The SIMKL id.</param>
/// <param name="Slug">The SIMKL slug.</param>
/// <param name="Tmdb">The TMDb id.</param>
/// <param name="Tvdb">The TVDB id.</param>
/// <param name="Imdb">The IMDb id.</param>
public sealed record SimklIds(long Simkl, string? Slug, int Tmdb, int Tvdb, string? Imdb);

/// <summary>A title.</summary>
/// <param name="Title">The display title.</param>
/// <param name="Year">The release year.</param>
/// <param name="Ids">The ids.</param>
public sealed record SimklMedia(string? Title, int? Year, SimklIds Ids);

/// <summary>One row of a user's library.</summary>
/// <param name="Status">The watchlist status; empty in ids-only responses.</param>
/// <param name="UserRating">The user's 1 to 10 rating.</param>
/// <param name="LastWatchedAt">When the title was last watched, in UTC.</param>
/// <param name="Media">The title.</param>
/// <param name="AnimeType">The anime format (tv, movie, ...), for anime only.</param>
public sealed record SimklLibraryItem(string Status, int? UserRating, DateTime? LastWatchedAt, SimklMedia Media, string? AnimeType);

/// <summary>A user's library, or a slice of it. A list is empty when SIMKL omits it.</summary>
/// <param name="Movies">The movies.</param>
/// <param name="Shows">The shows.</param>
/// <param name="Anime">The anime.</param>
public sealed record SimklLibrary(
    IReadOnlyList<SimklLibraryItem> Movies,
    IReadOnlyList<SimklLibraryItem> Shows,
    IReadOnlyList<SimklLibraryItem> Anime);

/// <summary>The last-change timestamps of a user's lists.</summary>
/// <param name="All">The newest timestamp, exactly as returned; empty when nothing ever happened.</param>
/// <param name="Raw">The whole response, to be saved and compared later.</param>
public sealed record SimklActivities(string All, JsonElement Raw)
{
    private static readonly string[] Domains = ["tv_shows", "anime", "movies"];

    /// <summary>Gets a value indicating whether titles were removed from a list since <paramref name="previous"/>.</summary>
    /// <param name="previous">The saved activities.</param>
    /// <returns><see langword="true"/> when a removal timestamp moved.</returns>
    public bool RemovedChanged(SimklActivities previous) => Changed(previous, "removed_from_list");

    /// <summary>Gets a value indicating whether ratings changed since <paramref name="previous"/>.</summary>
    /// <param name="previous">The saved activities.</param>
    /// <returns><see langword="true"/> when a rating timestamp moved.</returns>
    public bool RatingsChanged(SimklActivities previous) => Changed(previous, "rated_at");

    private static string? Read(JsonElement root, string domain, string field)
        => root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty(domain, out var group)
            && group.ValueKind == JsonValueKind.Object
            && group.TryGetProperty(field, out var value)
                ? SimklJson.Value(value)
                : null;

    private bool Changed(SimklActivities previous, string field)
    {
        ArgumentNullException.ThrowIfNull(previous);
        foreach (var domain in Domains)
        {
            if (!string.Equals(Read(Raw, domain, field), Read(previous.Raw, domain, field), StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }
}

/// <summary>A title's detail record.</summary>
/// <param name="Media">The title.</param>
/// <param name="AnimeType">The anime format, for anime only.</param>
/// <param name="UsersRecommendations">What SIMKL's users recommend alongside it, best first.</param>
public sealed record SimklDetail(SimklMedia Media, string? AnimeType, IReadOnlyList<SimklRecommendation> UsersRecommendations);

/// <summary>One recommended title.</summary>
/// <param name="Media">The title.</param>
/// <param name="Type">The title type.</param>
/// <param name="AnimeType">The anime format, for anime only.</param>
public sealed record SimklRecommendation(SimklMedia Media, SimklType Type, string? AnimeType);

/// <summary>One entry of a trending file.</summary>
/// <param name="Media">The title.</param>
/// <param name="AnimeType">The anime format, for anime only.</param>
/// <param name="Overview">The synopsis.</param>
/// <param name="Rating">The SIMKL community rating.</param>
/// <param name="Genres">The genre names.</param>
public sealed record SimklTrendingItem(SimklMedia Media, string? AnimeType, string? Overview, double? Rating, IReadOnlyList<string> Genres);

/// <summary>
///     Maps SIMKL's untrusted JSON to the response types. A document that does not have the expected shape
///     throws <see cref="JsonException"/>; a single malformed row is skipped.
/// </summary>
internal static partial class SimklJson
{
    private static readonly string[] LibraryKeys = ["movies", "shows", "anime"];

    // The one place a JSON string is read: a lone surrogate such as "\ud800" parses but cannot be decoded.
    internal static string? Value(JsonElement element)
    {
        if (element.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        try
        {
            return element.GetString();
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    internal static SimklActivities Activities(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("all", out var all))
        {
            throw Malformed();
        }

        // "all" is null until something happens on the account. An unreadable string is not the same thing.
        var newest = all.ValueKind == JsonValueKind.Null ? string.Empty : Value(all) ?? throw Malformed();
        return new SimklActivities(newest, root);
    }

    // SIMKL answers older client ids with a bare null when there is nothing to send.
    internal static SimklLibrary LibraryOrNull(JsonElement root)
        => root.ValueKind == JsonValueKind.Null ? new SimklLibrary([], [], []) : Library(root);

    internal static SimklLibrary Library(JsonElement root)
    {
        // An empty library is {}. An object with other content only, such as an error body, must not pass for
        // one: it would read as every title having been removed.
        if (root.ValueKind != JsonValueKind.Object
            || (root.EnumerateObject().Any() && !LibraryKeys.Any(key => root.TryGetProperty(key, out _))))
        {
            throw Malformed();
        }

        return new SimklLibrary(LibraryItems(root, "movies"), LibraryItems(root, "shows"), LibraryItems(root, "anime"));
    }

    internal static long AccountId(JsonElement root)
        => Member(root, "account") is { } account && Positive(account, "id") is { } id ? id : throw Malformed();

    internal static SimklDetail Detail(JsonElement root, SimklType type)
    {
        var media = Media(root) ?? throw Malformed();
        var recommendations = new List<SimklRecommendation>();
        foreach (var row in Rows(root, "users_recommendations"))
        {
            if (Media(row) is { } recommended)
            {
                recommendations.Add(new SimklRecommendation(recommended, TypeOf(Text(row, "type"), type), Text(row, "anime_type")));
            }
        }

        return new SimklDetail(media, Text(root, "anime_type"), recommendations);
    }

    internal static IReadOnlyList<SimklTrendingItem> Trending(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Array)
        {
            throw Malformed();
        }

        var items = new List<SimklTrendingItem>();
        foreach (var row in root.EnumerateArray())
        {
            if (Media(row) is not { } media)
            {
                continue;
            }

            var genres = new List<string>();
            foreach (var genre in Rows(row, "genres"))
            {
                if (Value(genre) is { } name)
                {
                    genres.Add(name);
                }
            }

            double? rating = Member(row, "ratings") is { } ratings
                && Member(ratings, "simkl") is { } simkl
                && simkl.TryGetProperty("rating", out var value)
                && value.ValueKind == JsonValueKind.Number
                && value.TryGetDouble(out var number)
                    ? number
                    : null;

            // Trending files carry a release date (MM/dd/yyyy) instead of a year.
            if (media.Year is null
                && DateTime.TryParseExact(Text(row, "release_date"), "MM/dd/yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var released))
            {
                media = media with { Year = released.Year };
            }

            items.Add(new SimklTrendingItem(media, Text(row, "anime_type"), Text(row, "overview"), rating, genres));
        }

        return items;
    }

    private static List<SimklLibraryItem> LibraryItems(JsonElement root, string key)
    {
        var items = new List<SimklLibraryItem>();
        if (!root.TryGetProperty(key, out var rows))
        {
            return items;
        }

        if (rows.ValueKind != JsonValueKind.Array)
        {
            throw Malformed();
        }

        foreach (var row in rows.EnumerateArray())
        {
            if ((Member(row, "movie") ?? Member(row, "show")) is not { } title || Media(title) is not { } media)
            {
                continue;
            }

            int? rating = Positive(row, "user_rating") is { } score and <= 10 ? (int)score : null;
            DateTime? watched = DateTime.TryParse(
                Text(row, "last_watched_at"),
                CultureInfo.InvariantCulture,
                DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal,
                out var parsed)
                    ? parsed
                    : null;

            // Ids-only responses carry no status.
            items.Add(new SimklLibraryItem(Text(row, "status") ?? string.Empty, rating, watched, media, Text(row, "anime_type")));
        }

        return items;
    }

    // Null when the element has no positive SIMKL id, which makes the row unusable.
    private static SimklMedia? Media(JsonElement element)
    {
        if (Member(element, "ids") is not { } ids
            || (Positive(ids, "simkl") ?? Positive(ids, "simkl_id")) is not { } simkl)
        {
            return null;
        }

        var slug = Text(ids, "slug");
        var imdb = Text(ids, "imdb");
        return new SimklMedia(
            Text(element, "title"),
            Small(element, "year") is var year and > 0 ? year : null,
            new SimklIds(
                simkl,
                slug is not null && SlugPattern().IsMatch(slug) ? slug : null,
                Small(ids, "tmdb"),
                Small(ids, "tvdb"),
                imdb is not null && ImdbPattern().IsMatch(imdb) ? imdb : null));
    }

    private static SimklType TypeOf(string? type, SimklType fallback) => type switch
    {
        "movie" => SimklType.Movie,
        "tv" or "show" => SimklType.Show,
        "anime" => SimklType.Anime,
        _ => fallback,
    };

    private static JsonElement? Member(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.Object
                ? value
                : null;

    private static IEnumerable<JsonElement> Rows(JsonElement element, string name)
    {
        if (element.ValueKind == JsonValueKind.Object
            && element.TryGetProperty(name, out var value)
            && value.ValueKind == JsonValueKind.Array)
        {
            foreach (var row in value.EnumerateArray())
            {
                yield return row;
            }
        }
    }

    private static string? Text(JsonElement element, string name)
        => element.ValueKind == JsonValueKind.Object && element.TryGetProperty(name, out var value) ? Value(value) : null;

    // SIMKL sends numbers both bare and quoted.
    private static long? Positive(JsonElement element, string name)
    {
        if (element.ValueKind != JsonValueKind.Object || !element.TryGetProperty(name, out var value))
        {
            return null;
        }

        long number = 0;
        var read = value.ValueKind switch
        {
            JsonValueKind.Number => value.TryGetInt64(out number),
            JsonValueKind.String => long.TryParse(Value(value), NumberStyles.None, CultureInfo.InvariantCulture, out number),
            _ => false,
        };
        return read && number > 0 ? number : null;
    }

    private static int Small(JsonElement element, string name)
        => Positive(element, name) is { } number and <= int.MaxValue ? (int)number : 0;

    private static JsonException Malformed() => new("The SIMKL response does not have the expected shape.");

    [GeneratedRegex(@"\A[A-Za-z0-9_-]{1,200}\z")]
    private static partial Regex SlugPattern();

    [GeneratedRegex(@"\Att[0-9]{1,12}\z")]
    private static partial Regex ImdbPattern();
}
#pragma warning restore SA1402, SA1649
