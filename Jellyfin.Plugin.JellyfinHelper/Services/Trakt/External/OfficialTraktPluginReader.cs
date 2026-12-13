using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Xml;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External;

/// <summary>
///     Reads a per-user OAuth token out of the OFFICIAL Jellyfin Trakt plugin's persisted configuration so the
///     Helper can source Trakt recommendations through that plugin's single registered app, instead of
///     registering a second Trakt app of its own. On a Trakt free account only one connected app is allowed per
///     account, so a second app would collide with the official plugin; sourcing through it keeps Trakt seeing
///     exactly one app.
///     <para>
///     This is deliberately the ONLY place that knows the foreign plugin's on-disk layout (file name, XML element
///     names, its hardcoded client id). Everything the Helper does with the official plugin flows through here, so
///     a future change to that plugin is a single-file edit. The reader is strictly READ-ONLY on the token: it
///     never refreshes or writes anything back. Trakt refresh tokens are single-use and rotate on refresh, and the
///     official plugin owns that lifecycle; refreshing here would silently break the official plugin, so an expired
///     token is skipped and left for the official plugin to rotate on its own cycle.
///     </para>
/// </summary>
public sealed class OfficialTraktPluginReader : IOfficialTraktPluginReader
{
    /// <summary>
    ///     The official Trakt plugin's hardcoded client id (from its public <c>TraktUris.ClientId</c>). Outbound
    ///     recommendation calls made with a token sourced here MUST use this id so Trakt attributes the request to
    ///     the same single app the token was issued to.
    /// </summary>
    public const string OfficialTraktClientId = "bfdd2e032c30c35b368f97ef4ec81587b899bcb028b91a1d4ba5589a4b6a7267";

    private const string LogSource = "Trakt";

    // A plugin configuration XML is tiny (a handful of users). Cap the read so a corrupt or hostile file on the
    // shared config path cannot stream an unbounded body into memory while we parse it.
    private const long MaxConfigBytes = 4L * 1024 * 1024;

    private readonly IPluginLogService _pluginLog;
    private readonly ILogger<OfficialTraktPluginReader> _logger;

    // Whether the official plugin is installed and active. A delegate (not a hard IPluginManager dependency) so
    // the reader stays host-free and unit-testable, and so a Jellyfin without the plugin manager cannot break DI.
    private readonly Func<bool> _isPresent;

    // Absolute path to the official plugin's config file (<PluginConfigurationsPath>/Trakt.xml), or null when the
    // Jellyfin paths service was unavailable at construction.
    private readonly string? _configPath;

    /// <summary>
    ///     Initializes a new instance of the <see cref="OfficialTraktPluginReader"/> class.
    /// </summary>
    /// <param name="isPresent">Returns whether the official Trakt plugin is installed and active.</param>
    /// <param name="configPath">Absolute path to the official plugin's <c>Trakt.xml</c>, or null when unknown.</param>
    /// <param name="pluginLog">The plugin log service.</param>
    /// <param name="logger">The logger. Never receives a token value.</param>
    public OfficialTraktPluginReader(
        Func<bool> isPresent,
        string? configPath,
        IPluginLogService pluginLog,
        ILogger<OfficialTraktPluginReader> logger)
    {
        _isPresent = isPresent ?? throw new ArgumentNullException(nameof(isPresent));
        _configPath = configPath;
        _pluginLog = pluginLog ?? throw new ArgumentNullException(nameof(pluginLog));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    /// <inheritdoc />
    public bool IsPresent()
    {
        try
        {
            return _isPresent();
        }
        catch (Exception ex)
        {
            // A presence probe must never throw into discovery or the UI. The broad catch is intentional (the
            // injected delegate calls the host IPluginManager, whose failure modes we do not control), so treat
            // ANY non-fatal failure as "absent" (no Trakt source usable). SonarCloud S2221 flags
            // this generic catch - it is accepted by design here, not suppressed. Fatal process-ending exceptions
            // still propagate.
            if (ex.IsFatal())
            {
                throw;
            }

            _pluginLog.LogWarning(LogSource, "Official Trakt plugin presence probe failed; treating as absent.", ex, _logger);
            return false;
        }
    }

    /// <inheritdoc />
    public OfficialTraktToken? TryGetToken(Guid jellyfinUserId, DateTimeOffset now)
    {
        TryReadToken(jellyfinUserId, now, out var token);
        return token;
    }

    /// <inheritdoc />
    public bool TryReadToken(Guid jellyfinUserId, DateTimeOffset now, out OfficialTraktToken? token)
    {
        token = null;
        if (jellyfinUserId == Guid.Empty || string.IsNullOrEmpty(_configPath) || !File.Exists(_configPath))
        {
            return false;
        }

        List<(Guid UserId, OfficialTraktToken Token)> users;
        try
        {
            users = ParseUsers(_configPath);
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            // Malformed/locked/foreign-schema-changed config must degrade to "no token" (no usable source),
            // never throw. FileStream/XmlReader.Create can throw beyond IO/Xml (ArgumentException,
            // NotSupportedException, SecurityException, ...), so catch all non-fatal failures. No token material
            // is logged.
            _pluginLog.LogWarning(LogSource, "Could not read a token from the official Trakt plugin configuration.", logger: _logger);
            return false;
        }

        foreach (var (userId, candidate) in users)
        {
            // Expired tokens are intentionally skipped, not refreshed: the official plugin is the sole owner of
            // the single-use refresh token and rotates it on its own cycle. Refreshing here would invalidate its
            // token. The comparison is between absolute instants, correct no matter which clock the foreign
            // expiry was written against.
            if (userId == jellyfinUserId && candidate.AccessTokenExpiration > now)
            {
                token = candidate;
                return true;
            }
        }

        return true;
    }

    /// <inheritdoc />
    public IReadOnlyList<Guid> GetLinkedUserIds(DateTimeOffset now)
    {
        if (string.IsNullOrEmpty(_configPath) || !File.Exists(_configPath))
        {
            return [];
        }

        List<(Guid UserId, OfficialTraktToken Token)> users;
        try
        {
            users = ParseUsers(_configPath);
        }
        catch (Exception ex) when (!ex.IsFatal())
        {
            _pluginLog.LogWarning(LogSource, "Could not enumerate linked users from the official Trakt plugin configuration.", ex, _logger);
            return [];
        }

        var ids = new List<Guid>();
        var seen = new HashSet<Guid>();
        foreach (var (userId, token) in users)
        {
            // Only users whose token is still usable: a user we would skip in TryGetToken is not worth warming.
            // Dedupe via a set so a duplicate LinkedMbUserId in the foreign config yields one entry.
            if (token.AccessTokenExpiration > now && seen.Add(userId))
            {
                ids.Add(userId);
            }
        }

        return ids;
    }

    // Single hardened parse of the foreign config into our own (userId, token) pairs. Both TryGetToken and
    // GetLinkedUserIds build on this so there is exactly one place that knows the on-disk shape.
    private static List<(Guid UserId, OfficialTraktToken Token)> ParseUsers(string configPath)
    {
        using var fileStream = new FileStream(configPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);

        // Hardened reader: no DTD, no external entity/DOCTYPE resolution, bounded characters. The config lives on
        // the shared Jellyfin config path, so it is treated as untrusted input for parsing purposes.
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

        if (!reader.Read())
        {
            throw new XmlException("Official Trakt token inventory is missing.");
        }

        var inventory = new TokenInventoryParser();
        while (!reader.EOF)
        {
            inventory.ReadNode(reader);
        }

        return inventory.GetUsers();
    }

    // Keep layout and row state together so foreign schema changes cannot look like an empty inventory.
    private sealed class TokenInventoryParser
    {
        private readonly List<(Guid UserId, OfficialTraktToken Token)> _users = [];
        private string? _accessToken;
        private string? _linkedUserId;
        private string? _expiration;
        private bool _hasExpiration;
        private string? _configurationNamespace;
        private bool _insideUser;
        private bool _recognizedInventory;
        private bool _insideInventory;

        public List<(Guid UserId, OfficialTraktToken Token)> GetUsers()
        {
            Flush();
            if (!_recognizedInventory)
            {
                throw new XmlException("Official Trakt token inventory is not recognized.");
            }

            return _users;
        }

        public void ReadNode(XmlReader reader)
        {
            if (reader.NodeType == XmlNodeType.EndElement)
            {
                EndElement(reader.Depth);
            }

            if (reader.NodeType != XmlNodeType.Element)
            {
                reader.Read();
                return;
            }

            ReadElement(reader);
        }

        private static (Guid UserId, OfficialTraktToken Token)? TryBuildEntry(
            string? accessToken,
            string? linkedUserId,
            string? expiration)
        {
            if (!Guid.TryParse(linkedUserId, out var parsedUserId) || parsedUserId == Guid.Empty)
            {
                return null;
            }

            // A linked user with no usable access token is dropped (no Trakt source usable for them).
            // Whitespace-only is treated as absent: it would produce a malformed Authorization header, not a token.
            if (string.IsNullOrWhiteSpace(accessToken))
            {
                return null;
            }

            // The foreign plugin writes AccessTokenExpiration via XmlSerializer from DateTime.Now (LOCAL time, not
            // UTC - see TraktApi.RefreshUserAccessToken/PollForAccessToken). So:
            //   - a value carrying an offset (Kind=Local) round-trips to the correct absolute instant;
            //   - a value with no offset (Kind=Unspecified) must be read as the server's LOCAL time, which is the
            //     clock the official plugin used. Treating it as UTC here would skew validity by the UTC offset and
            //     wrongly accept or reject tokens depending on the server timezone.
            DateTimeOffset expiry;
            if (!string.IsNullOrEmpty(expiration)
                && DateTime.TryParse(
                    expiration,
                    CultureInfo.InvariantCulture,
                    DateTimeStyles.RoundtripKind,
                    out var parsedDateTime))
            {
                var localized = parsedDateTime.Kind == DateTimeKind.Unspecified
                    ? DateTime.SpecifyKind(parsedDateTime, DateTimeKind.Local)
                    : parsedDateTime;
                expiry = new DateTimeOffset(localized);
            }
            else
            {
                // No parseable expiry: treat as already expired so callers skip rather than use a token of unknown validity.
                expiry = DateTimeOffset.MinValue;
            }

            return (parsedUserId, new OfficialTraktToken(accessToken, expiry));
        }

        private void EndElement(int depth)
        {
            if (depth == 2 && _insideUser)
            {
                Flush();
                _insideUser = false;
            }

            if (depth == 1 && _insideInventory)
            {
                _insideInventory = false;
            }
        }

        private void ReadElement(XmlReader reader)
        {
            ValidateLayout(reader);
            if (reader.Depth == 0)
            {
                _configurationNamespace = reader.NamespaceURI;
            }

            // Content reads already advance past the end tag; another Read would skip minified siblings.
            switch (reader.LocalName)
            {
                case "TraktUsers":
                    BeginInventory(reader);
                    reader.Read();
                    break;
                case "TraktUser":
                    BeginUser(reader);
                    reader.Read();
                    break;
                case "AccessToken":
                    _accessToken = ReadCredentialField(reader);
                    break;
                case "LinkedMbUserId":
                    _linkedUserId = ReadCredentialField(reader);
                    break;
                case "AccessTokenExpiration":
                    _expiration = ReadCredentialField(reader);
                    _hasExpiration = true;
                    break;
                default:
                    reader.Read();
                    break;
            }
        }

        private void ValidateLayout(XmlReader reader)
        {
            if ((reader.Depth == 0 && reader.LocalName != "PluginConfiguration")
                || (_insideInventory && reader.Depth == 2 && (reader.LocalName != "TraktUser" || reader.NamespaceURI != _configurationNamespace)))
            {
                throw new XmlException("Official Trakt token inventory layout is not recognized.");
            }
        }

        private void BeginInventory(XmlReader reader)
        {
            if (reader.Depth != 1 || reader.NamespaceURI != _configurationNamespace || _recognizedInventory)
            {
                throw new XmlException("Official Trakt token inventory location is not recognized.");
            }

            _recognizedInventory = true;
            _insideInventory = !reader.IsEmptyElement;
        }

        private void BeginUser(XmlReader reader)
        {
            if (!_insideInventory || reader.Depth != 2 || reader.NamespaceURI != _configurationNamespace)
            {
                throw new XmlException("Official Trakt token row location is not recognized.");
            }

            Flush();
            _insideUser = !reader.IsEmptyElement;
        }

        private string ReadCredentialField(XmlReader reader)
        {
            if (!_insideUser || reader.Depth != 3 || reader.NamespaceURI != _configurationNamespace)
            {
                throw new XmlException("Official Trakt credential field location is not recognized.");
            }

            return reader.ReadElementContentAsString();
        }

        private void Flush()
        {
            if (_insideUser)
            {
                // A renamed expiry cannot establish unlinking; explicitly blank credentials still can.
                if (!_hasExpiration && !string.IsNullOrWhiteSpace(_accessToken) && Guid.TryParse(_linkedUserId, out var owner) && owner != Guid.Empty)
                {
                    throw new XmlException("Official Trakt credential expiration field is not recognized.");
                }

                var built = TryBuildEntry(_accessToken, _linkedUserId, _expiration);
                if (built is not null)
                {
                    _users.Add(built.Value);
                }
            }

            _accessToken = null;
            _linkedUserId = null;
            _expiration = null;
            _hasExpiration = false;
        }
    }
}
