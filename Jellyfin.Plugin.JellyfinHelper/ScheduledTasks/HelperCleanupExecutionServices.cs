using Jellyfin.Plugin.JellyfinHelper.Services.Cleanup;
using Jellyfin.Plugin.JellyfinHelper.Services.Link;
using Jellyfin.Plugin.JellyfinHelper.Services.Security;
using Jellyfin.Plugin.JellyfinHelper.Services.Seerr;

namespace Jellyfin.Plugin.JellyfinHelper.ScheduledTasks;

/// <summary>Cleanup execution, configuration and credentials.</summary>
/// <param name="ConfigHelper">Captured task configuration.</param>
/// <param name="TrackingService">Cleanup tracking.</param>
/// <param name="TrashService">Trash handling.</param>
/// <param name="LinkRepairService">Link repair.</param>
/// <param name="SeerrService">Seerr cleanup integration.</param>
/// <param name="SecretProtector">Credential protection.</param>
public sealed record HelperCleanupExecutionServices(ICleanupConfigHelper ConfigHelper, ICleanupTrackingService TrackingService, ITrashService TrashService, ILinkRepairService LinkRepairService, ISeerrIntegrationService SeerrService, ISecretProtector SecretProtector);
