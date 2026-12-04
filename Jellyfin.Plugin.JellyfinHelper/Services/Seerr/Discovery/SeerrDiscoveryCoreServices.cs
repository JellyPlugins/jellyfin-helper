using System.Net.Http;
using Jellyfin.Plugin.JellyfinHelper.Services.Arr;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;
using MediaBrowser.Controller.Library;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;

/// <summary>Transport and current watch/library ownership inputs.</summary>
/// <param name="HttpClientFactory">Named secure/insecure HTTP clients.</param>
/// <param name="WatchHistoryService">Scoped watch evidence.</param>
/// <param name="ArrIntegration">Configured Arr services.</param>
/// <param name="LibraryManager">Current physical library access.</param>
public sealed record SeerrDiscoveryCoreServices(IHttpClientFactory HttpClientFactory, IWatchHistoryService WatchHistoryService, IArrIntegrationService ArrIntegration, ILibraryManager LibraryManager);
