using System.Collections.Generic;

namespace Jellyfin.Plugin.JellyfinHelper.Api;

/// <summary>Shared HTTP response ownership and bounded queue state.</summary>
/// <param name="ActiveResponses">Responses still holding their admission.</param>
/// <param name="QueuedRequests">Admitted waiters not sending yet.</param>
/// <param name="ScopeEntries">Bounded provider/app scope entries.</param>
/// <param name="Deferrals">Capacity and cooldown deferrals.</param>
/// <param name="Scopes">Credential-free HTTP scope counters.</param>
public sealed record MetadataProviderState(int ActiveResponses, int QueuedRequests, int ScopeEntries, long Deferrals, IReadOnlyList<MetadataProviderScope> Scopes);
