using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Jellyfin.Plugin.JellyfinHelper.Services.Security;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery;

/// <summary>Runtime diagnostics and resource identity protection.</summary>
/// <param name="PluginLog">Existing plugin diagnostics.</param>
/// <param name="SecretProtector">Configured secret protection.</param>
/// <param name="VirtualItems">Physical-item admission.</param>
/// <param name="Logger">Consumer-category logger; this group neither creates nor reclassifies it.</param>
public sealed record SeerrDiscoveryRuntimeServices(IPluginLogService PluginLog, ISecretProtector SecretProtector, VirtualItemDetector VirtualItems, ILogger Logger);
