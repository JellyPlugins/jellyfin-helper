using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Globalization;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;

/// <summary>Optional authoritative rating, membership and metadata services.</summary>
/// <param name="Localization">Jellyfin rating mapping.</param>
/// <param name="ServerConfiguration">Current language and country policy.</param>
/// <param name="LinkedChildren">Authoritative BoxSet memberships.</param>
/// <param name="TitleMetadataCache">Scoped title observations.</param>
public sealed record SeerrDiscoveryOptionalServices(ILocalizationManager? Localization = null, IServerConfigurationManager? ServerConfiguration = null, ILinkedChildrenService? LinkedChildren = null, TitleMetadataCache? TitleMetadataCache = null);
