namespace Jellyfin.Plugin.JellyfinHelper.Api;

/// <summary>Raw detail bodies and coalesced acquisitions are bounded independently.</summary>
/// <param name="Entries">Cached raw detail entries.</param>
/// <param name="Bytes">Serialized detail/key bytes in use.</param>
/// <param name="ActiveFlights">Shared acquisitions in progress.</param>
/// <param name="Failures">Failed shared acquisitions.</param>
/// <param name="CacheBytes">Raw detail cache capacity.</param>
/// <param name="EntryBytes">Individual detail capacity.</param>
public sealed record MetadataDetailCacheState(int Entries, long Bytes, int ActiveFlights, long Failures, int CacheBytes, int EntryBytes);
