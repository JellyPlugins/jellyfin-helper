using System;

namespace Jellyfin.Plugin.JellyfinHelper.Api;

/// <summary>One hashed provider/app HTTP scope, not a metadata completeness claim.</summary>
/// <param name="Provider">Non-sensitive provider category.</param>
/// <param name="Scope">Hashed endpoint/app identity.</param>
/// <param name="References">Current active/queued references.</param>
/// <param name="RetryAtUtc">Earliest provider retry time.</param>
/// <param name="LastStatus">Last observed HTTP status.</param>
/// <param name="Counters">HTTP attempt/outcome counters.</param>
public sealed record MetadataProviderScope(string Provider, string Scope, int References, DateTime RetryAtUtc, int? LastStatus, MetadataProviderCounters Counters);
