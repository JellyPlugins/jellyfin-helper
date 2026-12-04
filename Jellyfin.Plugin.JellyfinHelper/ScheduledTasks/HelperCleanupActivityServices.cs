using Jellyfin.Plugin.JellyfinHelper.Services.Activity;

namespace Jellyfin.Plugin.JellyfinHelper.ScheduledTasks;

/// <summary>Observed user activity, separate from model fitting.</summary>
/// <param name="InsightsService">Watch activity insights.</param>
/// <param name="CacheService">Activity persistence.</param>
public sealed record HelperCleanupActivityServices(IUserActivityInsightsService InsightsService, IUserActivityCacheService CacheService);
