using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Jellyfin.Plugin.JellyfinHelper.Services.Statistics;
using Jellyfin.Plugin.JellyfinHelper.Services.Timeline;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyfinHelper.ScheduledTasks;

/// <summary>Host access and existing statistics services.</summary>
/// <param name="LibraryManager">Physical library access.</param>
/// <param name="FileSystem">Host filesystem.</param>
/// <param name="PluginLog">Plugin diagnostics.</param>
/// <param name="LoggerFactory">Task loggers.</param>
/// <param name="StatisticsService">Media statistics.</param>
/// <param name="CacheService">Statistics persistence.</param>
/// <param name="GrowthService">Growth timeline.</param>
public sealed record HelperCleanupHostServices(ILibraryManager LibraryManager, IFileSystem FileSystem, IPluginLogService PluginLog, ILoggerFactory LoggerFactory, IMediaStatisticsService StatisticsService, IStatisticsCacheService CacheService, IGrowthTimelineService GrowthService);
