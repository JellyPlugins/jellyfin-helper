using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Security;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.JellyfinHelper.Services.Simkl;

/// <summary>
///     Each user's SIMKL history as one JSON file, kept in memory after the first read.
/// </summary>
public sealed class SimklHistoryStore : ISimklHistoryStore, ISimklWatchedTitles
{
    /// <summary>The folder under the plugin data path that holds the history files.</summary>
    internal const string DirectoryName = "simkl-history-v1";

    private const string LogSource = "Simkl";

    // How long titles stay hidden after the official plugin's token went blank.
    private static readonly TimeSpan MissingLoginGrace = TimeSpan.FromDays(30);

    private readonly string _directory;
    private readonly Func<bool> _sourcingEnabled;
    private readonly TimeProvider _time;
    private readonly IPluginLogService _pluginLog;
    private readonly ILogger<SimklHistoryStore> _logger;
    private readonly Dictionary<Guid, Entry> _entries = [];
    private readonly Lock _gate = new();

    // One writer or deleter per user at a time, so disk and memory change in the same order.
    private readonly ConcurrentDictionary<Guid, SemaphoreSlim> _userGates = new();

    /// <summary>
    ///     Initializes a new instance of the <see cref="SimklHistoryStore"/> class.
    /// </summary>
    /// <param name="directory">The folder for the history files.</param>
    /// <param name="sourcingEnabled">Returns whether SIMKL is switched on right now.</param>
    /// <param name="time">The clock.</param>
    /// <param name="pluginLog">The plugin log service.</param>
    /// <param name="logger">The logger. Never receives a title or a token.</param>
    public SimklHistoryStore(
        string directory,
        Func<bool> sourcingEnabled,
        TimeProvider time,
        IPluginLogService pluginLog,
        ILogger<SimklHistoryStore> logger)
    {
        ArgumentException.ThrowIfNullOrEmpty(directory);
        _directory = directory;
        _sourcingEnabled = sourcingEnabled ?? throw new ArgumentNullException(nameof(sourcingEnabled));
        _time = time ?? throw new ArgumentNullException(nameof(time));
        _pluginLog = pluginLog ?? throw new ArgumentNullException(nameof(pluginLog));
        _logger = logger ?? throw new ArgumentNullException(nameof(logger));
    }

    // Replaced by tests to pause a save in the middle.
    internal Func<string, string, CancellationToken, Task> WriteFile { get; init; }
        = (path, contents, ct) => AtomicFile.WriteAllTextAsync(path, contents, cancellationToken: ct);

    /// <inheritdoc />
    public SimklHistory? Get(Guid userId)
    {
        lock (_gate)
        {
            return Load(userId)?.History;
        }
    }

    /// <inheritdoc />
    public bool TryGet(Guid userId, out SimklHistory? history)
    {
        lock (_gate)
        {
            var entry = Load(userId);
            history = entry?.History;
            return entry is not null;
        }
    }

    /// <inheritdoc />
    SimklWatchedSet ISimklWatchedTitles.Get(Guid userId)
    {
        if (!_sourcingEnabled())
        {
            return SimklWatchedSet.Empty;
        }

        lock (_gate)
        {
            if (Load(userId) is not { History: { } history } entry
                || IsAbandoned(history, _time.GetUtcNow().UtcDateTime))
            {
                return SimklWatchedSet.Empty;
            }

            return entry.Watched ??= SimklWatchedSet.Create(history.Items);
        }
    }

    /// <inheritdoc />
    public async Task SaveAsync(Guid userId, SimklHistory history, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(history);

        // The caller may go on changing its list, so the saved and the remembered rows are one copy.
        var snapshot = history with { Items = history.Items.ToArray() };
        var userGate = UserGate(userId);
        await userGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await WriteFile(PathFor(userId), JsonSerializer.Serialize(snapshot, JsonDefaults.Options), ct).ConfigureAwait(false);

            lock (_gate)
            {
                var entry = new Entry(snapshot);
                if (_entries.TryGetValue(userId, out var previous)
                    && previous.History is { } old
                    && old.AccountId == snapshot.AccountId
                    && old.Revision == snapshot.Revision)
                {
                    entry.Watched = previous.Watched;
                }

                _entries[userId] = entry;
            }
        }
        finally
        {
            userGate.Release();
        }
    }

    /// <inheritdoc />
    public void Delete(Guid userId)
    {
        var path = PathFor(userId);
        var userGate = UserGate(userId);

        // WaitAsync, not Wait: a blocking Wait would jump ahead of saves already queued.
        userGate.WaitAsync().GetAwaiter().GetResult();
        try
        {
            lock (_gate)
            {
                if (File.Exists(path))
                {
                    using var mutation = Plugin.Instance?.EnterDataMutation(path);
                    File.Delete(path);
                }

                _entries.Remove(userId);
            }
        }
        finally
        {
            userGate.Release();
        }
    }

    /// <summary>Tells whether the login has been gone for so long that the history no longer counts.</summary>
    /// <param name="history">The history.</param>
    /// <param name="nowUtc">The current time.</param>
    /// <returns><see langword="true"/> when the history must be ignored.</returns>
    internal static bool IsAbandoned(SimklHistory history, DateTime nowUtc)
        => history.LoginMissingSinceUtc is { } since && nowUtc - since >= MissingLoginGrace;

    private static bool IsComplete(SimklHistory history)
        => history.Version == SimklHistory.CurrentVersion
            && history.TokenFingerprint is not null
            && history.ActivitiesJson is not null
            && history.Items is not null
            && history.Items.All(item => item?.Status is not null);

    private SemaphoreSlim UserGate(Guid userId) => _userGates.GetOrAdd(userId, _ => new SemaphoreSlim(1, 1));

    private string PathFor(Guid userId) => Path.Join(_directory, userId.ToString("N", CultureInfo.InvariantCulture) + ".json");

    // Null when the file cannot be read right now; that answer is not remembered. Callers hold _gate.
    private Entry? Load(Guid userId)
    {
        var path = PathFor(userId);
        if (_entries.TryGetValue(userId, out var cached))
        {
            // Helper's data cleanup deletes the file under a running server; the copy in memory goes with it.
            if (cached.History is null || File.Exists(path))
            {
                return cached;
            }

            _entries.Remove(userId);
        }

        SimklHistory? history = null;
        try
        {
            history = JsonSerializer.Deserialize<SimklHistory>(File.ReadAllText(path), JsonDefaults.Options);
            if (history is null || !IsComplete(history))
            {
                history = null;
                Warn("A saved SIMKL history is incomplete or from another version; treating it as no history.");
            }
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException)
        {
            // Nothing saved yet.
        }
        catch (JsonException)
        {
            // The exception is not logged: a parser message can quote the file's content.
            Warn("A saved SIMKL history is corrupt; treating it as no history.");
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SecurityException)
        {
            Warn("A saved SIMKL history could not be read; it will be tried again.");
            return null;
        }

        return _entries[userId] = new Entry(history);
    }

    private void Warn(string message) => _pluginLog.LogWarning(LogSource, message, logger: _logger);

    private sealed class Entry(SimklHistory? history)
    {
        public SimklHistory? History { get; } = history;

        public SimklWatchedSet? Watched { get; set; }
    }
}
