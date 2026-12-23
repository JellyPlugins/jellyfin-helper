using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Playlist;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;
using Jellyfin.Plugin.JellyfinHelper.Services.Simkl;
using Jellyfin.Plugin.JellyfinHelper.Services.Trakt;

namespace Jellyfin.Plugin.JellyfinHelper.ScheduledTasks;

/// <summary>Scheduled recommendation and Discovery execution.</summary>
/// <param name="Engine">Recommendation engine.</param>
/// <param name="Cache">Published recommendation cache.</param>
/// <param name="Playlists">Private playlist publication.</param>
/// <param name="Seerr">Seerr discovery.</param>
/// <param name="Trakt">Trakt discovery.</param>
/// <param name="Simkl">SIMKL discovery.</param>
public sealed record HelperCleanupRecommendationServices(IRecommendationEngine Engine, IRecommendationCacheService Cache, IRecommendationPlaylistService Playlists, ISeerrDiscoveryService Seerr, ITraktDiscoveryService Trakt, ISimklDiscoveryService Simkl);
