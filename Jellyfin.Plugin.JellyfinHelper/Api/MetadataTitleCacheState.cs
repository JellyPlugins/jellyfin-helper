namespace Jellyfin.Plugin.JellyfinHelper.Api;

/// <summary>Bounded title observation cache, with explicit admission/persistence state.</summary>
/// <param name="Entries">Provider/configuration/language entries.</param>
/// <param name="SupplementalEntries">Supplemental entries among them.</param>
/// <param name="SerializedBytes">Conservative compact persistence byte budget in use.</param>
/// <param name="CapacityRejections">Observations that could not be admitted safely.</param>
/// <param name="Evictions">Bounded cache replacements, not history deletion.</param>
/// <param name="Activity">Lookup and persistence status.</param>
/// <param name="Capacity">Declared cache limits.</param>
public sealed record MetadataTitleCacheState(int Entries, int SupplementalEntries, long SerializedBytes, long CapacityRejections, long Evictions, MetadataCacheActivity Activity, MetadataTitleCacheLimits Capacity);
