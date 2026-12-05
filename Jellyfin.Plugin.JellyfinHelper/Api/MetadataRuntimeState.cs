using Jellyfin.Plugin.JellyfinHelper.Services.Common;

namespace Jellyfin.Plugin.JellyfinHelper.Api;

/// <summary>Runtime admission and resident models, without materializing or deleting models.</summary>
/// <param name="Memory">Actual runtime memory measurements.</param>
/// <param name="MemoryDeferrals">New work refused under pressure.</param>
/// <param name="ResidentModels">Currently resident personal ensembles.</param>
/// <param name="ResidentModelCapacity">Maximum admitted resident ensembles.</param>
/// <param name="ScoringWorkers">Current bounded worker limit.</param>
public sealed record MetadataRuntimeState(ResourceUsage Memory, long MemoryDeferrals, int ResidentModels, int ResidentModelCapacity, int ScoringWorkers);
