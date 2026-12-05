namespace Jellyfin.Plugin.JellyfinHelper.Api;

/// <summary>One scoped provider field; explicit empty values count as known, not guessed matches.</summary>
/// <param name="Field">Observed field name.</param>
/// <param name="KnownOrExplicitlyEmpty">Current known observations.</param>
/// <param name="StaleWithinFallback">Known observations past refresh freshness but within fallback.</param>
/// <param name="Expired">Raw fields no longer eligible for current use.</param>
public sealed record MetadataObservationField(string Field, int KnownOrExplicitlyEmpty, int StaleWithinFallback, int Expired);
