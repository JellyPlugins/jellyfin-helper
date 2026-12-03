namespace Jellyfin.Plugin.JellyfinHelper.Api;

/// <summary>Lookup counts and last confirmed optional persistence.</summary>
/// <param name="Hits">Successful projected lookups.</param>
/// <param name="Misses">Projected lookup misses.</param>
/// <param name="LastPersistenceSucceeded">Last persistence outcome; null when not attempted.</param>
public sealed record MetadataCacheActivity(long Hits, long Misses, bool? LastPersistenceSucceeded);
