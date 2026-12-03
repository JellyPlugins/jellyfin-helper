namespace Jellyfin.Plugin.JellyfinHelper.Api;

/// <summary>HTTP outcomes remain separate from field/feature completeness.</summary>
/// <param name="Requests">Actual admitted HTTP attempts.</param>
/// <param name="Successes">Successful HTTP statuses.</param>
/// <param name="Failures">Failed HTTP statuses/transport attempts.</param>
/// <param name="RateLimited">Explicit rate-limit statuses.</param>
public sealed record MetadataProviderCounters(long Requests, long Successes, long Failures, long RateLimited);
