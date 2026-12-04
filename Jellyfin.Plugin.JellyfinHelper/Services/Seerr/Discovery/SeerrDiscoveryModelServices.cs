using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;

/// <summary>User model and feedback persistence.</summary>
/// <param name="PerUserRegistry">User-scoped ensembles.</param>
/// <param name="Cache">Discovery publication cache.</param>
/// <param name="FeedbackStore">Original observed feedback.</param>
public sealed record SeerrDiscoveryModelServices(IPerUserEnsembleRegistry PerUserRegistry, DiscoveryCacheService Cache, IDiscoveryFeedbackStore FeedbackStore);
