using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Xml;
using System.Xml.Linq;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Simkl.External;

/// <summary>
///     Reads a per-user OAuth token out of the official Jellyfin SIMKL plugin's persisted configuration, so the
///     Helper needs no SIMKL app or login of its own. This is the only place that knows the foreign plugin's
///     on-disk layout and client id. It never refreshes or writes the token: the official plugin owns that.
/// </summary>
public sealed class OfficialSimklPluginReader : IOfficialSimklPluginReader
{
    /// <summary>
    ///     The official plugin's public client id. A token only works with the client id that issued it.
    /// </summary>
    public const string ClientId = "868dc2dcf0ce6e5a2feca8c0b2f3fbfa92ea30d20ec7983036cb053196b2e136";

    /// <summary>
    ///     The official plugin's configuration file, inside the plugin configurations directory.
    /// </summary>
    public const string ConfigFileName = "Jellyfin.Plugin.Simkl.xml";

    private const string TokenPrefix = "simkl_at_";

    private const string LogSource = "Simkl";

    // A handful of users fit many times over; the cap stops a corrupt or hostile file from filling memory.
    private const long MaxConfigBytes = 4L * 1024 * 1024;

    private readonly Func<bool> _isPresent;
    private readonly string? _configPath;
    private readonly IPluginLogService _pluginLog;
    private readonly ILogger<OfficialSimklPluginReader> _logger;

    /// <summary>
    ///     Initializes a new instance of the <see cref="OfficialSimklPluginReader"/> class.
    /// </summary>
    /// <param name="isPresent">Returns whether the official SIMKL plugin is installed and active.</param>
    /// <param name="configPath">Absolute path to the official plugin's configuration file, or null when unknown.</param>
    /// <param name="pluginLog">The plugin log service.</param>
    /// <param name="logger">The logger. Never receives a token value.</param>
    public OfficialSimklPluginReader(
        Func<bool> isPresent,
        string? configPath,
        IPluginLogService pluginLog,
        ILogger<OfficialSimklPluginReader> logger)
    {
        _isPresent = isPresent ?? throw new ArgumentNullException(nameof(isPresent));
        _configPath = configPath;
        _pluginLog = pluginLog ?? throw new ArgumentNullException(nameof(pluginLog));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <summary>
    ///     Gets the official plugin's id.
    /// </summary>
    public static Guid PluginId { get; } = new("07CAEF58-A94B-4211-A62C-F9774E04EBDB");

    /// <inheritdoc />
    public bool IsPresent()
    {
        try
        {
            return _isPresent();
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            _pluginLog.LogWarning(LogSource, "Official SIMKL plugin presence probe failed; treating as absent.", ex, _logger);
            return false;
        }
    }

    /// <inheritdoc />
    public SimklLogin Read(Guid jellyfinUserId, DateTimeOffset now)
    {
        if (jellyfinUserId == Guid.Empty || string.IsNullOrEmpty(_configPath))
        {
            return new SimklLogin(SimklLoginState.Unknown, null);
        }

        try
        {
            return Classify(FindUser(Load(_configPath), jellyfinUserId), now);
        }
        catch (FileNotFoundException)
        {
            // The plugin has not saved anything yet. A missing directory is not caught here: it says nothing
            // about the user's login.
            return new SimklLogin(SimklLoginState.Missing, null);
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            // The exception is not logged: a parser message can quote the file's content.
            _pluginLog.LogWarning(LogSource, "Could not read a login from the official SIMKL plugin configuration.", logger: _logger);
            return new SimklLogin(SimklLoginState.Unknown, null);
        }
    }

    private static XDocument Load(string configPath)
    {
        using var fileStream = new FileStream(configPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

        // The file is on the shared Jellyfin config path, so it is parsed as untrusted input.
        var settings = new XmlReaderSettings
        {
            DtdProcessing = DtdProcessing.Prohibit,
            XmlResolver = null,
            MaxCharactersFromEntities = 0,
            MaxCharactersInDocument = MaxConfigBytes,
            CloseInput = true,
            IgnoreComments = true,
            IgnoreProcessingInstructions = true,
        };

        using var reader = XmlReader.Create(fileStream, settings);
        return XDocument.Load(reader);
    }

    // Returns null when the user has no row. A changed layout throws, so it cannot pass for a signed-out user.
    private static XElement? FindUser(XDocument document, Guid jellyfinUserId)
    {
        var root = document.Root;
        if (root is null || root.Name.LocalName != "PluginConfiguration")
        {
            throw new XmlException("Official SIMKL configuration is not recognized.");
        }

        var ns = root.Name.Namespace;
        var inventories = root.Elements(ns + "UserConfigs").ToList();
        if (inventories.Count != 1 || inventories[0].Elements().Any(row => row.Name != ns + "UserConfig"))
        {
            throw new XmlException("Official SIMKL user inventory is not recognized.");
        }

        XElement? match = null;
        foreach (var row in inventories[0].Elements())
        {
            if (!Guid.TryParse(row.Element(ns + "Id")?.Value, out var id))
            {
                throw new XmlException("Official SIMKL user id field is not recognized.");
            }

            if (id == jellyfinUserId)
            {
                match ??= row;
            }
        }

        return match;
    }

    private static SimklLogin Classify(XElement? user, DateTimeOffset now)
    {
        if (user is null)
        {
            return new SimklLogin(SimklLoginState.Missing, null);
        }

        // Sign-out leaves an empty element behind, so an absent one means the layout changed.
        var token = user.Element(user.Name.Namespace + "UserToken")?.Value
            ?? throw new XmlException("Official SIMKL token field is not recognized.");
        if (string.IsNullOrWhiteSpace(token))
        {
            return new SimklLogin(SimklLoginState.Missing, null);
        }

        if (!token.StartsWith(TokenPrefix, StringComparison.Ordinal))
        {
            return new SimklLogin(SimklLoginState.Outdated, null);
        }

        // As in the Trakt reader: a renamed expiry is inconclusive, an unreadable value counts as expired.
        var expiration = user.Element(user.Name.Namespace + "TokenExpiresAt")?.Value
            ?? throw new XmlException("Official SIMKL expiry field is not recognized.");

        // The plugin stores UTC, so a value without an offset is UTC.
        return DateTimeOffset.TryParse(expiration, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var expiry)
            && expiry > now
                ? new SimklLogin(SimklLoginState.Usable, token)
                : new SimklLogin(SimklLoginState.Expired, null);
    }
}
