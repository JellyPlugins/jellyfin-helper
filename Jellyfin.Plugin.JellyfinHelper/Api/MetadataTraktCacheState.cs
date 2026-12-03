namespace Jellyfin.Plugin.JellyfinHelper.Api;

/// <summary>Trakt caches are process-local, independently bounded and do not store precision history.</summary>
/// <param name="PersonalEntries">Cached personal results.</param>
/// <param name="TrendingEntries">Cached personal trending rankings.</param>
/// <param name="BackoffEntries">Personal failure/empty backoffs.</param>
/// <param name="ActiveFetches">Reserved personal fetches.</param>
/// <param name="UserCapacity">Entry/fetch admission capacity.</param>
/// <param name="CapacityDeferrals">Refused admissions.</param>
public sealed record MetadataTraktCacheState(int PersonalEntries, int TrendingEntries, int BackoffEntries, int ActiveFetches, int UserCapacity, long CapacityDeferrals);
