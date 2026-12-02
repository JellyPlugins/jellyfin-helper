using System;
using System.Collections.Generic;
using System.IO;
using Jellyfin.Plugin.JellyfinHelper.Configuration;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Playlist;
using MediaBrowser.Common;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Common.Plugins;
using MediaBrowser.Model.Plugins;
using MediaBrowser.Model.Serialization;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyfinHelper;

/// <summary>
///     The main plugin.
/// </summary>
public partial class Plugin : BasePlugin<PluginConfiguration>, IHasWebPages
{
    private readonly IApplicationPaths _applicationPaths;
    private readonly ILogger<Plugin> _logger;
    private readonly IApplicationHost? _host;

    /// <summary>
    ///     Initializes a new instance of the <see cref="Plugin" /> class.
    /// </summary>
    /// <param name="applicationPaths">Instance of the <see cref="IApplicationPaths" /> interface.</param>
    /// <param name="xmlSerializer">Instance of the <see cref="IXmlSerializer" /> interface.</param>
    /// <param name="logger">Logger instance for diagnostic output.</param>
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer, ILogger<Plugin> logger)
        : this(applicationPaths, xmlSerializer, logger, null)
    {
    }

    /// <summary>Initializes a new instance of the <see cref="Plugin"/> class with native uninstall services.</summary>
    /// <param name="applicationPaths">Host-owned application paths.</param>
    /// <param name="xmlSerializer">Host configuration serializer.</param>
    /// <param name="logger">Diagnostic logger.</param>
    /// <param name="host">Native service resolver; absent hosts never authorize name-based playlist deletion.</param>
    public Plugin(IApplicationPaths applicationPaths, IXmlSerializer xmlSerializer, ILogger<Plugin> logger, IApplicationHost? host)
        : base(applicationPaths, xmlSerializer)
    {
        _applicationPaths = applicationPaths;
        _logger = logger;
        _host = host;
        Instance = this;
        Api.UserDiscoveryController.ClearRateLimitState();
        ReportClampedConfigValues();
    }

    /// <inheritdoc />
    public override string Name => "Jellyfin Helper";

    /// <inheritdoc />
    public override Guid Id => Guid.Parse("0c737645-5cbb-4bd8-80c7-d377b560aaa4");

    /// <inheritdoc />
    public override string Description =>
        "Automated cleanup (trickplay, empty folders, subtitles, link repair), media statistics, ML-powered smart recommendations, user activity insights, trash bin, Arr/Seerr integration.";

    /// <summary>
    ///     Gets the current plugin instance.
    /// </summary>
    public static Plugin? Instance { get; private set; }

    /// <summary>
    ///     Gets the logger for use by internal helpers that share the plugin's logging category.
    /// </summary>
    internal ILogger<Plugin> Logger => _logger;

    internal PluginDataLifecycle DataLifecycle { get; } = new();

    internal IDisposable? EnterDataMutation(string path)
    {
        if (!Path.IsPathFullyQualified(path))
        {
            return null;
        }

        var comparison = OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;
        var configuration = Path.IsPathFullyQualified(ConfigurationFilePath) && string.Equals(Path.GetFullPath(path), Path.GetFullPath(ConfigurationFilePath), comparison);
        var data = _applicationPaths.DataPath;
        var owned = configuration || PluginDataManifest.IsOwnedDataPath(path, data) || PluginDataManifest.IsUnder(path, DataFolderPath)
            || (Path.IsPathFullyQualified(data) && PluginDataManifest.IsUnder(path, Path.Join(data, "plugins", PluginDataManifest.PluginDirectoryName)));
        return owned ? DataLifecycle.Enter() : null;
    }

    /// <inheritdoc />
    public override void SaveConfiguration(PluginConfiguration config)
    {
        using var mutation = DataLifecycle.Enter();
        base.SaveConfiguration(config);
    }

    /// <inheritdoc />
    public override void UpdateConfiguration(BasePluginConfiguration configuration)
    {
        using var mutation = DataLifecycle.Enter();
        if (configuration is PluginConfiguration config)
        {
            config.NormalizeAlphaRange();
        }

        base.UpdateConfiguration(configuration);
    }

    /// <inheritdoc />
    public override void OnUninstalling()
    {
        try
        {
            DataLifecycle.CloseAndDrainAsync().WaitAsync(TimeSpan.FromSeconds(30)).GetAwaiter().GetResult();
            IReadOnlySet<Guid>? retainedOwners = null;
            try
            {
                retainedOwners = CleanupRecommendationPlaylists();
            }
            catch (Exception exception) when (!exception.IsFatal())
            {
                _logger.LogWarning(exception, "Native playlist inventory cleanup is unresolved; playlist evidence is retained while independent data can be removed");
            }

            CleanupDataFiles(retainedOwners);
        }
        catch (Exception exception) when (!exception.IsFatal())
        {
            _logger.LogWarning(exception, "Uninstall cleanup could not safely complete; unresolved data is retained");
        }
        finally
        {
            Api.UserDiscoveryController.ClearRateLimitState();
            base.OnUninstalling();
        }
    }

    /// <inheritdoc />
    public IEnumerable<PluginPageInfo> GetPages()
    {
        return
        [
            new PluginPageInfo
            {
                Name = Name,
                DisplayName = "Jellyfin Helper",
                EnableInMainMenu = true,
                MenuIcon = "handyman",
                EmbeddedResourcePath = GetType().Namespace + ".PluginPages.configPage.html"
            },
        ];
    }

    /// <summary>
    ///     Surfaces any config values that were clamped during XML deserialization as a single warning line per affected property.
    /// </summary>
    private void ReportClampedConfigValues()
    {
        // BasePlugin<T>.Configuration is lazily materialised - in the real host it is populated before this ctor runs, but tests spin up a bare Plugin instance without a serializer wiring, so Configuration may still be null here.
        PluginConfiguration? config;
        try
        {
            config = Configuration;
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            // Guarded like the rest of the LogDebug calls in this class so a future
            // parameterized message does not accidentally regress the CA1873 pattern.
            if (_logger.IsEnabled(LogLevel.Debug))
            {
                _logger.LogDebug(ex, "[Configuration] Configuration unavailable at startup; skipping clamp report");
            }

            return;
        }

        if (config is null)
        {
            return;
        }

        // Normalize alpha range BEFORE draining reports so any Min > Max swap is included in this drain rather than being silently discarded (PluginServiceRegistrator calls NormalizeAlphaRange during DI build, after the constructor drain already ran).
        config.NormalizeAlphaRange();

        var reports = config.DrainClampReports();
        if (reports.Count == 0)
        {
            return;
        }

        foreach (var entry in reports)
        {
            _logger.LogWarning(
                "[Configuration] Value for {Property} was outside its accepted range and was clamped: {Raw} -> {Clamped}",
                entry.PropertyName,
                entry.RawValue,
                entry.ClampedValue);
        }
    }

    /// <summary>
    ///     Deletes all persistent data files created by this plugin from the Jellyfin data directory.
    /// </summary>
    private void CleanupDataFiles(IReadOnlySet<Guid>? retainedPlaylistOwners)
    {
        new PluginDataCleaner(_logger).Clean(_applicationPaths.DataPath, DataFolderPath, ConfigurationFilePath, _applicationPaths.PluginsPath, retainedPlaylistOwners);
    }

    /// <summary>
    ///     Removes verified native recommendation playlists before their durable recovery evidence is cleaned.
    /// </summary>
    private IReadOnlySet<Guid>? CleanupRecommendationPlaylists()
    {
        if (_host?.Resolve<IRecommendationPlaylistService>() is RecommendationPlaylistService native)
        {
            using var deadline = new System.Threading.CancellationTokenSource(TimeSpan.FromSeconds(30));
            return native.RemoveVerifiedForUninstallWithRetentionAsync(deadline.Token).GetAwaiter().GetResult().RetainedOwners;
        }
        else
        {
            _logger.LogWarning("Native playlist uninstall inventory is unavailable; name-only folders and manual playlists remain untouched");
            return null;
        }
    }
}
