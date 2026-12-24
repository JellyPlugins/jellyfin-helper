using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Jellyfin.Plugin.JellyfinHelper.Services.Simkl;
using Jellyfin.Plugin.JellyfinHelper.Services.Simkl.External;
using Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Simkl;

/// <summary>When SIMKL is called, what is saved, and what the user is told, against the real history store.</summary>
public sealed class SimklHistorySyncServiceTests : IDisposable
{
    private const string T0 = "2026-12-22T11:00:00Z";
    private const string T1 = "2026-12-22T12:10:00Z";

    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly DateTime Start = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);
    private static readonly string[] FirstSync = ["account", "activities", "library:Show", "library:Movie", "library:Anime"];

    private static readonly long FirstRevision = new DateTimeOffset(Start).ToUnixTimeMilliseconds();

    private readonly string _root = Path.Join(Path.GetTempPath(), "opencode", "simkl-sync-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _user = Guid.NewGuid();
    private readonly Clock _clock = new();
    private readonly FakeReader _reader = new();
    private readonly FakeClient _client = new();
    private readonly List<string> _log = [];
    private readonly List<SimklHistorySyncService> _services = [];
    private SimklHistoryStore _store;
    private SimklHistorySyncService _sync;
    private bool _enabled = true;
    private bool _failSaves;

    public SimklHistorySyncServiceTests()
    {
        _store = NewStore();
        _sync = NewService();
        _client.Libraries[SimklType.Movie] = [Row(1, tmdb: 101)];
        _client.Libraries[SimklType.Show] = [Row(2, tmdb: 102, status: "watching")];
        _client.Libraries[SimklType.Anime] = [Row(3, tmdb: 103, animeType: "tv")];
    }

    public enum LookupEnd
    {
        Cancelled,
        Crashed,
        DiskFull,
    }

    private SimklHistory Saved => _store.Get(_user) ?? throw new InvalidOperationException("Nothing is saved.");

    [Fact]
    public async Task FirstSync_ReadsActivitiesThenEachTypeInOrder()
    {
        await SyncAsync();

        Assert.Equal(FirstSync, _client.TakeCalls());
        Assert.Equal(SimklHistory.CurrentVersion, Saved.Version);
        Assert.Equal(7, Saved.AccountId);
        Assert.Equal(FirstRevision, Saved.Revision);
        Assert.Equal(Start, Saved.LastCheckedAtUtc);
        Assert.Null(Saved.RetryAfterUtc);
        Assert.Equal(_client.Activities.Raw.GetRawText(), Saved.ActivitiesJson);
        Assert.Equal(64, Saved.TokenFingerprint.Length);
        Assert.Equal(
            [(1L, SimklType.Movie), (2L, SimklType.Show), (3L, SimklType.Anime)],
            Saved.Items.Select(item => (item.SimklId, item.Type)).Order());
        Assert.Equal(new SimklHistoryItem(3, SimklType.Anime, "tv", "completed", 8, Start.AddDays(-3), 103, 0, null, false), Item(3));
    }

    [Theory]
    [InlineData("account")]
    [InlineData("activities")]
    [InlineData("library:Show")]
    [InlineData("library:Movie")]
    [InlineData("library:Anime")]
    public async Task FirstSync_AnyTypeFails_SavesNothing(string failing)
    {
        _client.Fail(failing);

        await SyncAsync();

        Assert.Equal(FirstSync.TakeWhile(call => call != failing).Append(failing), _client.TakeCalls());
        Assert.Null(_store.Get(_user));
        Assert.Equal(SimklUserState.Unavailable, _sync.GetState(_user));
    }

    [Fact]
    public async Task FirstSync_TooLarge_SplitsByStatus()
    {
        foreach (var type in Enum.GetNames<SimklType>())
        {
            _client.Fail("library:" + type, SimklOutcome.TooLarge);
        }

        _client.StatusLibraries["library:Movie:dropped"] = [Row(1, status: "dropped")];
        _client.StatusLibraries["library:Show:hold"] = [Row(2, status: "hold")];

        await SyncAsync();

        string[] both = ["plantowatch", "completed", "dropped", "watching", "hold"];
        Assert.Equal(
            [
                "account", "activities",
                "library:Show", .. both.Select(status => "library:Show:" + status),
                "library:Movie", "library:Movie:plantowatch", "library:Movie:completed", "library:Movie:dropped",
                "library:Anime", .. both.Select(status => "library:Anime:" + status),
            ],
            _client.TakeCalls().Where(call => !call.StartsWith("detail", StringComparison.Ordinal)));
        Assert.Equal(["dropped", "hold"], Saved.Items.OrderBy(item => item.SimklId).Select(item => item.Status));
    }

    [Fact]
    public async Task FirstSync_OneStatusFails_SavesNothing()
    {
        _client.Fail("library:Show", SimklOutcome.TooLarge);
        _client.Fail("library:Show:hold", SimklOutcome.TooLarge);

        await SyncAsync();

        Assert.Null(_store.Get(_user));
    }

    [Fact]
    public async Task Unchanged_StopsAfterActivities()
    {
        await FirstSyncAsync();

        await SyncAsync();

        Assert.Equal(["activities"], _client.TakeCalls());
        Assert.Equal(FirstRevision, Saved.Revision);
        Assert.Equal(_clock.Value, Saved.LastCheckedAtUtc);
    }

    [Fact]
    public async Task Changed_UsesSavedTimestamp()
    {
        await FirstSyncAsync();
        _client.Activities = Activities(T1);
        _client.Changes = Library(movies: [Row(1, tmdb: 101, status: "dropped"), Row(4, tmdb: 104)]);

        await SyncAsync();

        Assert.Equal(["activities", "changes:" + T0], _client.TakeCalls());
        Assert.Equal([1L, 2L, 3L, 4L], Saved.Items.Select(item => item.SimklId).Order());
        Assert.Equal("dropped", Item(1).Status);
        Assert.Equal(FirstRevision + 1, Saved.Revision);
        Assert.Equal(_client.Activities.Raw.GetRawText(), Saved.ActivitiesJson);
    }

    [Fact]
    public async Task ChangesWithoutAnyDifference_KeepTheRevision()
    {
        await FirstSyncAsync();
        _client.Activities = Activities(T1);
        _client.Changes = Library(movies: [Row(1, tmdb: 101)]);

        await SyncAsync();

        Assert.Equal(FirstRevision, Saved.Revision);
        Assert.Contains(T1, Saved.ActivitiesJson, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("", T1, true)]
    [InlineData("", "", false)]
    public async Task EmptySavedTimestamp_IsNeverSent(string before, string after, bool imports)
    {
        _client.Activities = Activities(before);
        await FirstSyncAsync();
        _client.Activities = Activities(after);
        _client.Libraries[SimklType.Movie] = [Row(9, tmdb: 109)];

        await SyncAsync();

        Assert.Equal(imports ? FirstSync[1..] : ["activities"], _client.TakeCalls());
        Assert.Equal(imports, Saved.Items.Any(item => item.SimklId == 9));
        Assert.Equal(!imports, Saved.Items.Any(item => item.SimklId == 1));
    }

    [Theory]
    [InlineData("changes:" + T0)]
    [InlineData("ids")]
    [InlineData("ratings:" + T0)]
    public async Task ChangesTooLarge_ImportsEverythingAgain(string tooLarge)
    {
        await FirstSyncAsync();
        _client.Activities = Activities(T1, removed: T1, rated: T1);
        _client.Ids = Library(movies: [Row(1)]);
        _client.Fail(tooLarge, SimklOutcome.TooLarge);
        _client.Libraries[SimklType.Movie] = [Row(9, tmdb: 109)];

        await SyncAsync();

        Assert.Equal([tooLarge, .. FirstSync[2..]], _client.TakeCalls()[^4..]);
        Assert.Equal([2L, 3L, 9L], Saved.Items.Select(item => item.SimklId).Order());
        Assert.Equal(FirstRevision + 1, Saved.Revision);
    }

    [Fact]
    public async Task ChangesTooLarge_FailedImportKeepsEverything()
    {
        await FirstSyncAsync();
        var before = Saved;
        _client.Activities = Activities(T1);
        _client.Fail("changes:" + T0, SimklOutcome.TooLarge);
        _client.Fail("library:Anime");
        _client.Libraries[SimklType.Movie] = [];

        await SyncAsync();

        Assert.Equal(before.Items, Saved.Items);
        Assert.Equal(before.ActivitiesJson, Saved.ActivitiesJson);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task Removed_DropsMissingTitles(bool removed)
    {
        await FirstSyncAsync();
        _client.Activities = Activities(T1, removed: removed ? T1 : null);
        _client.Ids = Library(movies: [Row(1, status: string.Empty)], anime: [Row(3, status: string.Empty)]);

        await SyncAsync();

        Assert.Equal(removed, _client.TakeCalls().Contains("ids"));
        Assert.Equal(removed ? [1L, 3L] : [1L, 2L, 3L], Saved.Items.Select(item => item.SimklId).Order());
        Assert.Equal("completed", Item(1).Status);
        Assert.Equal(removed ? FirstRevision + 1 : FirstRevision, Saved.Revision);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RatingsChanged_UpdatesRating(bool rated)
    {
        await FirstSyncAsync();
        _client.Activities = Activities(T1, rated: rated ? T1 : null);
        _client.Ratings = Library(
            movies: [Row(1, rating: 3), Row(99, rating: 9)],
            shows: [Row(2, rating: null)]);

        await SyncAsync();

        Assert.Equal(rated, _client.TakeCalls().Contains("ratings:" + T0));
        Assert.Equal(rated ? 3 : 8, Item(1).Rating);
        Assert.Equal(rated ? null : 8, Item(2).Rating);
        Assert.Equal("watching", Item(2).Status);
        Assert.Equal(3, Saved.Items.Count);
    }

    [Theory]
    [InlineData("changes:" + T0)]
    [InlineData("ids")]
    [InlineData("ratings:" + T0)]
    public async Task ChangeFails_KeepsOldSnapshotAndItems(string failing)
    {
        await FirstSyncAsync();
        var before = Saved;
        _client.Activities = Activities(T1, removed: T1, rated: T1);
        _client.Changes = Library(movies: [Row(4, tmdb: 104)]);
        _client.Ids = Library(movies: [Row(4)]);
        _client.Fail(failing);

        await SyncAsync();

        Assert.Equal(before.Items, Saved.Items);
        Assert.Equal(before.ActivitiesJson, Saved.ActivitiesJson);
        Assert.Equal(before.Revision, Saved.Revision);
        Assert.Equal(SimklUserState.Ready, _sync.GetState(_user));

        _client.TakeCalls();
        _client.Failures.Clear();
        _clock.Advance(TimeSpan.FromMinutes(6));
        await SyncAsync();

        Assert.Contains("changes:" + T0, _client.TakeCalls());
        Assert.Null(Saved.RetryAfterUtc);
        Assert.Contains(T1, Saved.ActivitiesJson, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task WithinThirtyMinutes_MakesNoCalls(bool restarted)
    {
        await SyncAsync();
        _client.TakeCalls();
        if (restarted)
        {
            Restart();
        }

        _clock.Advance(TimeSpan.FromMinutes(29));
        await SyncAsync();
        Assert.Empty(_client.TakeCalls());

        _clock.Advance(TimeSpan.FromMinutes(2));
        await SyncAsync();
        Assert.Equal(["activities"], _client.TakeCalls());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DailyLimit_WaitsUntilRetryAfter(bool restarted)
    {
        await FirstSyncAsync();
        _client.Fail("activities", SimklOutcome.DailyLimit, TimeSpan.FromHours(3));
        await SyncAsync();
        Assert.Equal(_clock.Value.AddHours(3), Saved.RetryAfterUtc);
        _client.TakeCalls();
        _client.Failures.Clear();
        if (restarted)
        {
            Restart();
        }

        _clock.Advance(TimeSpan.FromMinutes(179));
        await SyncAsync();
        Assert.Empty(_client.TakeCalls());

        _clock.Advance(TimeSpan.FromMinutes(2));
        await SyncAsync();
        Assert.Equal(["activities"], _client.TakeCalls());
    }

    [Fact]
    public async Task DailyLimit_WithoutHistory_WaitsInMemory()
    {
        _client.Fail("library:Show", SimklOutcome.DailyLimit, TimeSpan.FromHours(3));
        await SyncAsync();
        _client.TakeCalls();
        _client.Failures.Clear();

        _clock.Advance(TimeSpan.FromMinutes(179));
        await SyncAsync();
        Assert.Empty(_client.TakeCalls());

        _clock.Advance(TimeSpan.FromMinutes(2));
        await SyncAsync();
        Assert.Equal(FirstSync, _client.TakeCalls());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedSync_WaitsFiveMinutes(bool withHistory)
    {
        if (withHistory)
        {
            await FirstSyncAsync();
        }

        _client.Fail("activities", SimklOutcome.Failed, TimeSpan.FromSeconds(1));
        await SyncAsync();
        _client.TakeCalls();

        // A new token does not cut the wait short.
        _reader.Token = "simkl_at_new";
        _clock.Advance(TimeSpan.FromMinutes(4));
        await SyncAsync();
        Assert.Empty(_client.TakeCalls());

        _clock.Advance(TimeSpan.FromMinutes(2));
        await SyncAsync();
        Assert.NotEmpty(_client.TakeCalls());
    }

    [Fact]
    public async Task FailureWithALongerWait_IsHonoured()
    {
        await FirstSyncAsync();
        _client.Fail("activities", SimklOutcome.Failed, TimeSpan.FromHours(1));

        await SyncAsync();

        Assert.Equal(_clock.Value.AddHours(1), Saved.RetryAfterUtc);
    }

    [Fact]
    public async Task NewTokenSameAccount_KeepsHistory()
    {
        await SyncAsync();
        _client.TakeCalls();
        var before = Saved;
        _reader.Token = "simkl_at_new";
        _clock.Advance(TimeSpan.FromMinutes(1));

        await SyncAsync();

        Assert.Equal(["account", "activities"], _client.TakeCalls());
        Assert.Equal(before.Items, Saved.Items);
        Assert.Equal(before.Revision, Saved.Revision);
        Assert.NotEqual(before.TokenFingerprint, Saved.TokenFingerprint);

        _clock.Advance(TimeSpan.FromMinutes(31));
        await SyncAsync();
        Assert.Equal(["activities"], _client.TakeCalls());
    }

    [Fact]
    public async Task NewTokenOtherAccount_StartsOver()
    {
        await FirstSyncAsync();
        _reader.Token = "simkl_at_new";
        _client.AccountId = 8;
        _client.Libraries[SimklType.Movie] = [Row(9, tmdb: 109)];
        _client.Libraries[SimklType.Show] = [];
        _client.Libraries[SimklType.Anime] = [];

        await SyncAsync();

        Assert.Equal(FirstSync, _client.TakeCalls());
        Assert.Equal(8, Saved.AccountId);
        Assert.Equal(9, Assert.Single(Saved.Items).SimklId);
    }

    [Fact]
    public async Task NewTokenOtherAccount_DropsTheOldHistoryEvenIfTheImportFails()
    {
        await FirstSyncAsync();
        _reader.Token = "simkl_at_new";
        _client.AccountId = 8;
        _client.Fail("activities");

        await SyncAsync();

        Assert.Null(_store.Get(_user));
    }

    [Fact]
    public async Task AccountCheckFails_KeepsHistoryAndStops()
    {
        await FirstSyncAsync();
        var before = Saved;
        _reader.Token = "simkl_at_new";
        _client.AccountId = 8;
        _client.Fail("account");

        await SyncAsync();

        Assert.Equal(["account"], _client.TakeCalls());
        Assert.Equal(before with { Items = Saved.Items, RetryAfterUtc = _clock.Value.AddMinutes(5) }, Saved);
        Assert.Equal(before.Items, Saved.Items);
    }

    [Fact]
    public async Task LoginMissing_StartsCountdown_ThenDeletesAfterThirtyDays()
    {
        await SyncAsync();
        _client.TakeCalls();
        _reader.State = SimklLoginState.Missing;
        _clock.Advance(TimeSpan.FromMinutes(1)); // Still inside the 30-minute throttle.
        var signedOut = _clock.Value;

        await SyncAsync();
        Assert.Equal(signedOut, Saved.LoginMissingSinceUtc);

        _clock.Advance(TimeSpan.FromDays(29));
        await SyncAsync();
        Assert.Equal(signedOut, Saved.LoginMissingSinceUtc);
        Assert.Equal(FirstRevision, Saved.Revision);

        _clock.Advance(TimeSpan.FromDays(1));
        await SyncAsync();
        Assert.Null(_store.Get(_user));
        Assert.Empty(_client.TakeCalls());
    }

    [Theory]
    [InlineData("simkl_at_first", 0)]
    [InlineData("simkl_at_new", 2)]
    public async Task UsableLogin_ClearsCountdown(string token, int expectedCalls)
    {
        await SyncAsync();
        _reader.State = SimklLoginState.Missing;
        await SyncAsync();
        _client.TakeCalls();
        _reader.State = SimklLoginState.Usable;
        _reader.Token = token;

        await SyncAsync();

        Assert.Null(Saved.LoginMissingSinceUtc);
        Assert.Equal(3, Saved.Items.Count);
        Assert.Equal(expectedCalls, _client.TakeCalls().Length);
    }

    [Theory]
    [InlineData(SimklLoginState.Unknown)]
    [InlineData(SimklLoginState.Expired)]
    public async Task InconclusiveLogin_NeitherStartsNorClearsCountdown(SimklLoginState state)
    {
        await FirstSyncAsync();
        _reader.State = state;
        await SyncAsync();
        Assert.Null(Saved.LoginMissingSinceUtc);

        _reader.State = SimklLoginState.Missing;
        await SyncAsync();
        var since = Saved.LoginMissingSinceUtc;
        _reader.State = state;
        _clock.Advance(TimeSpan.FromDays(31));
        await SyncAsync();

        Assert.NotNull(since);
        Assert.Equal(since, Saved.LoginMissingSinceUtc);
        Assert.Empty(_client.TakeCalls());
    }

    [Fact]
    public async Task ParallelRequests_RunOnce()
    {
        var release = _client.Block("activities");

        Parallel.For(0, 20, _ => _sync.RequestSync(_user));
        await EventuallyAsync(() => _client.Calls.Contains("activities"));
        _sync.RequestSync(_user);
        release.SetResult();
        await EventuallyAsync(() => _store.Get(_user) is not null);

        Assert.Equal(FirstSync, _client.TakeCalls());

        // The user is free again afterwards.
        _clock.Advance(TimeSpan.FromMinutes(31));
        await EventuallyAsync(() =>
        {
            _sync.RequestSync(_user);
            return !_client.Calls.IsEmpty;
        });
    }

    [Fact]
    public async Task OneUsersFailure_DoesNotAffectAnother()
    {
        var other = Guid.NewGuid();
        _client.FailingUser = other;

        await _sync.SyncAsync(other, TestContext.Current.CancellationToken);
        await SyncAsync();

        Assert.Null(_store.Get(other));
        Assert.Equal(SimklUserState.Unavailable, _sync.GetState(other));
        Assert.Equal(SimklUserState.Ready, _sync.GetState(_user));
        Assert.Equal(3, Saved.Items.Count);
    }

    [Fact]
    public async Task MissingTmdb_ResolvedFromDetailOnce()
    {
        _client.Libraries[SimklType.Movie] = [.. Enumerable.Range(1000, 1010).Select(id => Row(id))];
        _client.Details = (type, id) => Detail(id, tmdb: id == 1000 ? 0 : (int)id * 2, imdb: "tt" + id);

        await FirstSyncAsync(takeCalls: false);
        Assert.Equal(1000, DetailCalls().Length);
        Assert.Equal(FirstRevision + 1, Saved.Revision);
        Assert.Equal(2002, Item(1001).TmdbId);
        Assert.Equal("tt1001", Item(1001).ImdbId);
        Assert.True(Item(1000).IdsResolved);
        Assert.Equal(0, Item(1000).TmdbId);

        await SyncAsync();
        Assert.Equal(10, DetailCalls().Length);
        Assert.Equal(FirstRevision + 2, Saved.Revision);

        _clock.Advance(TimeSpan.FromMinutes(31));
        await SyncAsync();
        Assert.Equal(["activities"], _client.TakeCalls());
    }

    [Fact]
    public async Task FirstImport_IsSavedBeforeTheLookupsAndReportsImportingUntilTheyEnd()
    {
        _client.Libraries[SimklType.Anime] = [Row(10, animeType: "tv"), Row(11, animeType: "tv")];
        _client.Details = (_, id) => Detail(id, tmdb: (int)id * 2);
        var release = _client.Block("detail:Anime:11");

        _sync.RequestSync(_user);
        await EventuallyAsync(() => _client.Calls.Contains("detail:Anime:11"));

        Assert.Equal(4, Saved.Items.Count);
        Assert.Equal(FirstRevision, Saved.Revision);
        Assert.False(Item(10).IdsResolved);
        Assert.Equal(SimklUserState.Importing, _sync.GetState(_user));
        _reader.State = SimklLoginState.Expired;
        Assert.Equal(SimklUserState.Importing, _sync.GetState(_user));
        _reader.State = SimklLoginState.Usable;

        release.SetResult();
        await EventuallyAsync(() => _sync.GetState(_user) == SimklUserState.Ready);
        Assert.Equal((20, 22), (Item(10).TmdbId, Item(11).TmdbId));
        Assert.Equal(FirstRevision + 1, Saved.Revision);
    }

    [Theory]
    [InlineData(LookupEnd.Cancelled)]
    [InlineData(LookupEnd.Crashed)]
    [InlineData(LookupEnd.DiskFull)]
    public async Task InterruptedLookups_KeepTheImportAndGoOnNextTime(LookupEnd end)
    {
        _client.Libraries[SimklType.Movie] = [Row(10), Row(11)];
        var release = _client.Block("detail:Movie:11");
        using var cancel = new CancellationTokenSource();
        var running = _sync.SyncAsync(_user, cancel.Token);
        await EventuallyAsync(() => _client.Calls.Contains("detail:Movie:11"));
        switch (end)
        {
            case LookupEnd.Cancelled:
                await cancel.CancelAsync();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);
                break;
            case LookupEnd.Crashed:
                _client.Crash = new InvalidOperationException();
                release.SetResult();
                await running;
                break;
            default:
                _failSaves = true;
                release.SetResult();
                await running;
                break;
        }

        Assert.Equal(4, Saved.Items.Count);
        Assert.Equal(FirstRevision, Saved.Revision);
        Assert.Equal(SimklUserState.Ready, _sync.GetState(_user));

        release.TrySetResult();
        _client.Crash = null;
        _failSaves = false;
        _client.TakeCalls();
        _clock.Advance(TimeSpan.FromMinutes(31));
        await SyncAsync();

        Assert.Equal(["activities", "detail:Movie:10", "detail:Movie:11"], _client.TakeCalls().Order());
        Assert.True(Item(10).IdsResolved && Item(11).IdsResolved);
        Assert.Equal(FirstRevision + 1, Saved.Revision);
    }

    [Fact]
    public async Task LaterSync_StaysReadyDuringItsLookups()
    {
        await FirstSyncAsync();
        _client.Activities = Activities(T1);
        _client.Changes = Library(movies: [Row(10)]);
        var release = _client.Block("detail:Movie:10");
        var running = SyncAsync();
        await EventuallyAsync(() => _client.Calls.Contains("detail:Movie:10"));

        Assert.Equal(SimklUserState.Ready, _sync.GetState(_user));
        Assert.Contains(Saved.Items, item => item.SimklId == 10);

        release.SetResult();
        await running;
        Assert.True(Item(10).IdsResolved);
    }

    [Fact]
    public async Task SwitchedOff_EndsTheLookups()
    {
        _client.Libraries[SimklType.Movie] = [Row(10), Row(11), Row(12)];
        _client.Details = (_, id) =>
        {
            _enabled = false;
            return Detail(id, tmdb: 500);
        };

        await SyncAsync();

        Assert.Equal(["detail:Movie:10"], DetailCalls());
        Assert.Equal(500, Item(10).TmdbId);
    }

    [Fact]
    public async Task IdsAreLookedUpOnlyWhereTheyHelpMatching()
    {
        _client.Libraries[SimklType.Movie] = [Row(10, status: "plantowatch"), Row(11, tmdb: 111), Row(12, imdb: "tt12")];
        _client.Libraries[SimklType.Show] = [];
        _client.Libraries[SimklType.Anime] =
        [
            Row(20, tmdb: 120, animeType: "movie"), Row(21, imdb: "tt21", animeType: "movie"), Row(22, imdb: "tt22", animeType: "tv"),
        ];

        await SyncAsync();

        Assert.Equal(["detail:Anime:20", "detail:Anime:22", "detail:Movie:12"], DetailCalls().Order());
    }

    [Theory]
    [InlineData(SimklOutcome.Failed, false, 3)]
    [InlineData(SimklOutcome.Failed, true, 1)]
    [InlineData(SimklOutcome.DailyLimit, false, 1)]
    public async Task FailedLookup_IsLeftForLaterAndDoesNotFailTheSync(SimklOutcome outcome, bool retryAfter, int expectedLookups)
    {
        _client.Libraries[SimklType.Movie] = [Row(10), Row(11), Row(12)];
        _client.Fail("detail:Movie:10", outcome, retryAfter ? TimeSpan.FromHours(1) : null);

        await FirstSyncAsync(takeCalls: false);

        Assert.Equal(expectedLookups, DetailCalls().Length);
        Assert.False(Item(10).IdsResolved);
        Assert.Null(Saved.RetryAfterUtc);

        _client.Failures.Clear();
        await SyncAsync();
        Assert.Contains("detail:Movie:10", DetailCalls());
        Assert.All(Saved.Items.Where(item => item.Type == SimklType.Movie), item => Assert.True(item.IdsResolved));
    }

    [Fact]
    public async Task TitlesWhoseLookupKeepsFailing_DoNotHoldUpTheRest()
    {
        _client.Libraries[SimklType.Movie] = [.. Enumerable.Range(1000, 1010).Select(id => Row(id))];
        for (var id = 1000; id < 2000; id++)
        {
            _client.Fail("detail:Movie:" + id);
        }

        await FirstSyncAsync();
        await SyncAsync();

        Assert.All(Enumerable.Range(2000, 10), id => Assert.True(Item(id).IdsResolved));
    }

    [Fact]
    public async Task ChangedRow_KeepsResolvedIds()
    {
        _client.Libraries[SimklType.Movie] = [Row(10)];
        _client.Details = (_, id) => Detail(id, tmdb: 500, imdb: "tt500");
        await FirstSyncAsync();
        _client.Activities = Activities(T1);
        _client.Changes = Library(movies: [Row(10, status: "dropped", imdb: "tt501")]);

        await SyncAsync();

        Assert.Empty(DetailCalls());
        Assert.Equal(("dropped", 500, "tt501", true), (Item(10).Status, Item(10).TmdbId, Item(10).ImdbId, Item(10).IdsResolved));
    }

    [Fact]
    public async Task Disabled_MakesNoCalls()
    {
        _enabled = false;

        await SyncAsync();

        Assert.Empty(_client.TakeCalls());
        Assert.Null(_store.Get(_user));
    }

    [Theory]
    [InlineData(SimklLoginState.Outdated, false, SimklUserState.SignInAgain)]
    [InlineData(SimklLoginState.Outdated, true, SimklUserState.SignInAgain)]
    [InlineData(SimklLoginState.Missing, true, SimklUserState.SignInAgain)]
    [InlineData(SimklLoginState.Expired, true, SimklUserState.Ready)]
    [InlineData(SimklLoginState.Missing, false, SimklUserState.NotLinked)]
    [InlineData(SimklLoginState.Expired, false, SimklUserState.SignInAgain)]
    [InlineData(SimklLoginState.Usable, true, SimklUserState.Ready)]
    [InlineData(SimklLoginState.Usable, false, SimklUserState.Importing)]
    [InlineData(SimklLoginState.Unknown, true, SimklUserState.Ready)]
    [InlineData(SimklLoginState.Unknown, false, SimklUserState.Unavailable)]
    public async Task GetState_WithoutAnAttempt(SimklLoginState login, bool saved, SimklUserState expected)
    {
        if (saved)
        {
            await SyncAsync();
        }

        _reader.State = login;

        Assert.Equal(expected, _sync.GetState(_user));
    }

    [Theory]
    [InlineData(SimklOutcome.Unauthorized, SimklUserState.SignInAgain)]
    [InlineData(SimklOutcome.Failed, SimklUserState.Unavailable)]
    [InlineData(SimklOutcome.DailyLimit, SimklUserState.Unavailable)]
    public async Task GetState_AfterAFailedFirstSync(SimklOutcome outcome, SimklUserState expected)
    {
        _client.Fail("activities", outcome);
        await SyncAsync();
        Assert.Equal(expected, _sync.GetState(_user));

        _client.Failures.Clear();
        _clock.Advance(TimeSpan.FromMinutes(61)); // Longer than any of these waits.
        await SyncAsync();
        Assert.Equal(SimklUserState.Ready, _sync.GetState(_user));
    }

    [Theory]
    [InlineData(SimklLoginState.Usable, SimklUserState.Importing)]
    [InlineData(SimklLoginState.Unknown, SimklUserState.Importing)]
    [InlineData(SimklLoginState.Outdated, SimklUserState.SignInAgain)]
    [InlineData(SimklLoginState.Expired, SimklUserState.SignInAgain)]
    [InlineData(SimklLoginState.Missing, SimklUserState.NotLinked)]
    public async Task GetState_WhileTheFirstSyncRuns(SimklLoginState login, SimklUserState expected)
    {
        var release = _client.Block("library:Show");
        var running = SyncAsync();
        await EventuallyAsync(() => _client.Calls.Contains("library:Show"));
        _reader.State = login;

        Assert.Equal(expected, _sync.GetState(_user));

        release.SetResult();
        await running;
    }

    [Fact]
    public async Task Dispose_CancelsRunningSyncsAndStopsNewOnes()
    {
        _client.Block("activities");
        _sync.RequestSync(_user);
        await EventuallyAsync(() => _client.Calls.Contains("activities"));

        _sync.Dispose();
        await EventuallyAsync(() => _client.Cancelled);
        _client.TakeCalls();
        _sync.RequestSync(_user);
        _sync.Dispose();

        Assert.Empty(_client.TakeCalls());
        Assert.Null(_store.Get(_user));
    }

    [Fact]
    public async Task UnexpectedError_IsLoggedWithoutItsTextAndRetriedLater()
    {
        _client.Crash = new InvalidOperationException("simkl_at_first Secret Title 4242");

        _sync.RequestSync(_user);
        await EventuallyAsync(() => _log.Count > 0);

        var entry = Assert.Single(_log);
        Assert.Contains(nameof(InvalidOperationException), entry, StringComparison.Ordinal);
        Assert.DoesNotContain("simkl_at_", entry, StringComparison.Ordinal);
        Assert.DoesNotContain("Secret", entry, StringComparison.Ordinal);

        _client.Crash = null;
        _client.TakeCalls();
        await SyncAsync();
        Assert.Empty(_client.TakeCalls());
        _clock.Advance(TimeSpan.FromMinutes(6));
        await SyncAsync();
        Assert.Equal(SimklUserState.Ready, _sync.GetState(_user));
    }

    [Fact]
    public async Task Revision_NeverRepeatsAcrossAccountsOrReimports()
    {
        await SyncAsync();
        var first = Saved.Revision;

        // Another account, in the same millisecond.
        _reader.Token = "simkl_at_new";
        _client.AccountId = 8;
        await SyncAsync();
        var second = Saved.Revision;
        Assert.True(second > first);

        // Deleted and imported again, in the same millisecond.
        _store.Delete(_user);
        await SyncAsync();
        var third = Saved.Revision;
        Assert.True(third > second);

        // The same after a restart, when only the clock is left to go by.
        _store.Delete(_user);
        Restart();
        _clock.Advance(TimeSpan.FromSeconds(1));
        await SyncAsync();
        Assert.True(Saved.Revision > third);
        Assert.InRange(Saved.Revision, 1, (1L << 53) - 1);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IdsAnswerWithoutAnyKnownTitle_IsCheckedByAFullImport(bool reallyEmpty)
    {
        await FirstSyncAsync();
        _client.Activities = Activities(T1, removed: T1);
        if (reallyEmpty)
        {
            foreach (var type in Enum.GetValues<SimklType>())
            {
                _client.Libraries[type] = [];
            }
        }

        await SyncAsync();

        Assert.Equal(["activities", "changes:" + T0, "ids", .. FirstSync[2..]], _client.TakeCalls());
        Assert.Equal(reallyEmpty ? 0 : 3, Saved.Items.Count);
        Assert.Equal(reallyEmpty ? FirstRevision + 1 : FirstRevision, Saved.Revision);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FailedSave_WaitsThirtyMinutes(bool withHistory)
    {
        if (withHistory)
        {
            await FirstSyncAsync();
        }

        _failSaves = true;
        await SyncAsync();
        Assert.NotEmpty(_client.TakeCalls());
        Assert.Equal(withHistory ? SimklUserState.Ready : SimklUserState.Unavailable, _sync.GetState(_user));

        _failSaves = false;
        _clock.Advance(TimeSpan.FromMinutes(29));
        await SyncAsync();
        Assert.Empty(_client.TakeCalls());

        _clock.Advance(TimeSpan.FromMinutes(2));
        await SyncAsync();
        Assert.NotEmpty(_client.TakeCalls());
        Assert.Equal(_clock.Value, Saved.LastCheckedAtUtc);
    }

    [Theory]
    [InlineData(3 * 60)]
    [InlineData(10)]
    public async Task DailyLimitPlusFailedSave_KeepsTheLaterWait(int limitMinutes)
    {
        await FirstSyncAsync();
        _client.Fail("activities", SimklOutcome.DailyLimit, TimeSpan.FromMinutes(limitMinutes));
        _failSaves = true;
        await SyncAsync();
        _client.TakeCalls();
        _client.Failures.Clear();
        _failSaves = false;
        var wait = Math.Max(limitMinutes, 30);

        _clock.Advance(TimeSpan.FromMinutes(wait - 1));
        await SyncAsync();
        Assert.Empty(_client.TakeCalls());

        _clock.Advance(TimeSpan.FromMinutes(2));
        await SyncAsync();
        Assert.Equal(["activities"], _client.TakeCalls());
    }

    [Theory]
    [InlineData(SimklLoginState.Usable)]
    [InlineData(SimklLoginState.Missing)]
    public async Task UnreadableHistory_IsLeftAloneWithoutCalls(SimklLoginState login)
    {
        await FirstSyncAsync();
        var path = Assert.Single(Directory.GetFiles(_root));
        var before = await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken);
        Restart();
        _reader.State = login;

        // Another process holding the file makes the read fail but would not stop it from being replaced.
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            await SyncAsync();
            Assert.Equal(SimklUserState.Unavailable, _sync.GetState(_user));
        }

        Assert.Empty(_client.TakeCalls());
        Assert.Equal(before, await File.ReadAllTextAsync(path, TestContext.Current.CancellationToken));

        _reader.State = SimklLoginState.Usable;
        await SyncAsync();
        Assert.Equal(["activities"], _client.TakeCalls());
    }

    [Fact]
    public async Task RequestSync_ReportsImportingBeforeItReturns_EvenAfterAFailure()
    {
        _client.Fail("activities");
        await SyncAsync();
        Assert.Equal(SimklUserState.Unavailable, _sync.GetState(_user));
        _client.Failures.Clear();
        _clock.Advance(TimeSpan.FromMinutes(6));

        // The background work cannot get past reading the login until the state has been checked.
        using var release = new ManualResetEventSlim();
        _reader.HoldBackground(release);
        _sync.RequestSync(_user);
        var state = _sync.GetState(_user);
        release.Set();

        Assert.Equal(SimklUserState.Importing, state);
        await EventuallyAsync(() => _sync.GetState(_user) == SimklUserState.Ready);
    }

    [Theory]
    [InlineData(SimklLoginState.Outdated, SimklUserState.SignInAgain)]
    [InlineData(SimklLoginState.Expired, SimklUserState.SignInAgain)]
    [InlineData(SimklLoginState.Missing, SimklUserState.NotLinked)]
    public async Task RequestSync_WithoutAUsableLogin_NeverReportsImporting(SimklLoginState login, SimklUserState expected)
    {
        _reader.State = login;
        using var release = new ManualResetEventSlim();
        _reader.HoldBackground(release);
        _sync.RequestSync(_user);
        var state = _sync.GetState(_user);
        release.Set();
        await EventuallyAsync(() => _reader.BackgroundReads > 0);

        Assert.Equal(expected, state);
        Assert.Equal(expected, _sync.GetState(_user));
    }

    [Fact]
    public async Task RequestSync_NotDue_StopsReportingImporting()
    {
        _client.Fail("activities");
        await SyncAsync();
        _client.TakeCalls();

        _sync.RequestSync(_user);

        await EventuallyAsync(() => _sync.GetState(_user) == SimklUserState.Unavailable);
        Assert.Empty(_client.TakeCalls());
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task RejectedToken_WaitsThirtyMinutesUnlessTheUserSignsInAgain(bool withHistory, bool restarted)
    {
        if (withHistory)
        {
            await FirstSyncAsync();
        }

        _client.Fail("activities", SimklOutcome.Unauthorized);
        await SyncAsync();
        _client.TakeCalls();
        if (restarted)
        {
            Restart();
        }

        _clock.Advance(TimeSpan.FromMinutes(29));
        await SyncAsync();
        Assert.Empty(_client.TakeCalls());
        Assert.Equal(withHistory ? SimklUserState.Ready : SimklUserState.SignInAgain, _sync.GetState(_user));

        _clock.Advance(TimeSpan.FromMinutes(2));
        await SyncAsync();
        Assert.NotEmpty(_client.TakeCalls());

        _client.Failures.Clear();
        _reader.Token = "simkl_at_new";
        Assert.Equal(withHistory ? SimklUserState.Ready : SimklUserState.Importing, _sync.GetState(_user));
        await SyncAsync();
        Assert.Equal(withHistory ? ["account", "activities"] : FirstSync, _client.TakeCalls());
        Assert.Equal(SimklUserState.Ready, _sync.GetState(_user));
    }

    [Fact]
    public async Task FailureUnderANewToken_IsNotHiddenByTheOldTokensRejection()
    {
        _client.Fail("activities", SimklOutcome.Unauthorized);
        await SyncAsync();
        _reader.Token = "simkl_at_new";
        _client.Fail("activities");
        await SyncAsync();
        _client.TakeCalls();
        Assert.Equal(SimklUserState.Unavailable, _sync.GetState(_user));

        _clock.Advance(TimeSpan.FromMinutes(4));
        await SyncAsync();
        Assert.Empty(_client.TakeCalls());

        _clock.Advance(TimeSpan.FromMinutes(2));
        await SyncAsync();
        Assert.NotEmpty(_client.TakeCalls());
    }

    [Fact]
    public async Task DailyLimit_IsNotBypassedByANewToken()
    {
        _client.Fail("activities", SimklOutcome.DailyLimit, TimeSpan.FromHours(3));
        await SyncAsync();
        _client.TakeCalls();
        _reader.Token = "simkl_at_new";
        _clock.Advance(TimeSpan.FromMinutes(179));

        await SyncAsync();

        Assert.Empty(_client.TakeCalls());
    }

    [Theory]
    [InlineData("changes:" + T0)]
    [InlineData("ids")]
    public async Task CancelledChange_KeepsTheSnapshotAndRepeatsTheSameRequest(string interrupted)
    {
        await FirstSyncAsync();
        var before = await File.ReadAllTextAsync(Directory.GetFiles(_root)[0], TestContext.Current.CancellationToken);
        _client.Activities = Activities(T1, removed: T1);
        _client.Changes = Library(movies: [Row(4, tmdb: 104)]);
        _client.Ids = Library(movies: [Row(1), Row(4)]);
        var block = _client.Block(interrupted);
        using var cancel = new CancellationTokenSource();
        var running = _sync.SyncAsync(_user, cancel.Token);
        await EventuallyAsync(() => _client.Calls.Contains(interrupted));

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => running);

        Assert.Equal(before, await File.ReadAllTextAsync(Directory.GetFiles(_root)[0], TestContext.Current.CancellationToken));
        _client.TakeCalls();
        block.SetResult();
        await SyncAsync();
        Assert.Equal(["activities", "changes:" + T0, "ids"], _client.TakeCalls());
        Assert.Equal([1L, 4L], Saved.Items.Select(item => item.SimklId).Order());
    }

    public void Dispose()
    {
        foreach (var service in _services)
        {
            service.Dispose();
        }

        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static SimklActivities Activities(string all, string? removed = null, string? rated = null)
    {
        var movies = new { removed_from_list = removed ?? T0, rated_at = rated ?? T0 };
        return SimklJson.Activities(JsonSerializer.SerializeToElement(new { all = all.Length == 0 ? null : all, movies }));
    }

    private static SimklLibraryItem Row(
        long id, int tmdb = 0, string status = "completed", int? rating = 8, string? imdb = null, string? animeType = null)
        => new(status, rating, Start.AddDays(-3), new SimklMedia("Secret Title", 2020, new SimklIds(id, null, tmdb, 0, imdb)), animeType);

    private static SimklLibrary Library(
        SimklLibraryItem[]? movies = null, SimklLibraryItem[]? shows = null, SimklLibraryItem[]? anime = null)
        => new(movies ?? [], shows ?? [], anime ?? []);

    private static SimklDetail Detail(long id, int tmdb = 0, string? imdb = null)
        => new(new SimklMedia("Secret Title", 2020, new SimklIds(id, null, tmdb, 0, imdb)), null, []);

    private static async Task EventuallyAsync(Func<bool> condition)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        limit.CancelAfter(Timeout);
        while (!condition())
        {
            await Task.Delay(5, limit.Token);
        }
    }

    private Task SyncAsync() => _sync.SyncAsync(_user, TestContext.Current.CancellationToken);

    // Leaves the user with a saved history and the next check due.
    private async Task FirstSyncAsync(bool takeCalls = true)
    {
        await SyncAsync();
        Assert.NotNull(_store.Get(_user));
        _clock.Advance(TimeSpan.FromMinutes(31));
        if (takeCalls)
        {
            _client.TakeCalls();
        }
    }

    private SimklHistoryItem Item(long id) => Saved.Items.Single(item => item.SimklId == id);

    private string[] DetailCalls() => [.. _client.TakeCalls().Where(call => call.StartsWith("detail:", StringComparison.Ordinal))];

    private void Restart()
    {
        _store = NewStore();
        _sync = NewService();
    }

    private SimklHistoryStore NewStore() => new(
        _root,
        () => _enabled,
        _clock,
        TestMockFactory.CreatePluginLogService(),
        NullLogger<SimklHistoryStore>.Instance)
    {
        WriteFile = (path, contents, ct) => _failSaves
            ? Task.FromException(new IOException("disk full"))
            : AtomicFile.WriteAllTextAsync(path, contents, cancellationToken: ct),
    };

    private SimklHistorySyncService NewService()
    {
        var log = new Mock<IPluginLogService>();
        log.Setup(l => l.LogWarning(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<Exception?>(), It.IsAny<ILogger?>()))
            .Callback((string _, string message, Exception? error, ILogger? _) => _log.Add(message + error));
        var service = new SimklHistorySyncService(
            _reader, _client, _store, () => _enabled, _clock, log.Object, NullLogger<SimklHistorySyncService>.Instance);
        _services.Add(service);
        return service;
    }

    private sealed class Clock : TimeProvider
    {
        public DateTime Value { get; private set; } = Start;

        public void Advance(TimeSpan by) => Value += by;

        public override DateTimeOffset GetUtcNow() => new(Value);
    }

    private sealed class FakeReader : IOfficialSimklPluginReader
    {
        private ManualResetEventSlim? _hold;
        private int _testThread;
        private int _backgroundReads;

        public SimklLoginState State { get; set; } = SimklLoginState.Usable;

        public string Token { get; set; } = "simkl_at_first";

        public int BackgroundReads => Volatile.Read(ref _backgroundReads);

        // Makes every thread but the calling one wait until released. After that every read counts: the test has
        // given its thread back to the pool by then, and on a busy pool that thread is the one that does the work.
        public void HoldBackground(ManualResetEventSlim release)
        {
            _testThread = Environment.CurrentManagedThreadId;
            _hold = release;
        }

        public bool IsPresent() => true;

        public SimklLogin Read(Guid jellyfinUserId, DateTimeOffset now)
        {
            if (_hold is { } hold && (hold.IsSet || Environment.CurrentManagedThreadId != _testThread))
            {
                Assert.True(hold.Wait(Timeout));
                Interlocked.Increment(ref _backgroundReads);
            }

            return new SimklLogin(State, State == SimklLoginState.Usable ? Token : null);
        }
    }

    // Answers from its properties, records every call by name, and can fail or hold any of them.
    private sealed class FakeClient : ISimklApiClient
    {
        private readonly ConcurrentDictionary<string, TaskCompletionSource> _blocks = new();

        public ConcurrentQueue<string> Calls { get; } = new();

        public Dictionary<string, (SimklOutcome Outcome, TimeSpan? RetryAfter)> Failures { get; } = [];

        public Dictionary<SimklType, SimklLibraryItem[]> Libraries { get; } = [];

        public Dictionary<string, SimklLibraryItem[]> StatusLibraries { get; } = [];

        public long AccountId { get; set; } = 7;

        public SimklActivities Activities { get; set; } = SimklHistorySyncServiceTests.Activities(T0);

        public SimklLibrary Changes { get; set; } = Library();

        public SimklLibrary Ids { get; set; } = Library();

        public SimklLibrary Ratings { get; set; } = Library();

        public Func<SimklType, long, SimklDetail> Details { get; set; } = (_, id) => Detail(id);

        public Guid? FailingUser { get; set; }

        public Exception? Crash { get; set; }

        public bool Cancelled { get; private set; }

        public void Fail(string call, SimklOutcome outcome = SimklOutcome.Failed, TimeSpan? retryAfter = null)
            => Failures[call] = (outcome, retryAfter);

        public TaskCompletionSource Block(string call)
            => _blocks[call] = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        public string[] TakeCalls()
        {
            var calls = Calls.ToArray();
            Calls.Clear();
            return calls;
        }

        public Task<SimklResult<SimklActivities>> GetActivitiesAsync(Guid userId, string token, CancellationToken ct)
            => AnswerAsync("activities", userId, () => Activities, ct);

        public Task<SimklResult<SimklLibrary>> GetLibraryAsync(Guid userId, string token, SimklType type, string? status, CancellationToken ct)
        {
            var call = "library:" + type + (status is null ? string.Empty : ":" + status);
            var rows = status is null ? Libraries[type] : StatusLibraries.GetValueOrDefault(call, []);
            return AnswerAsync(
                call,
                userId,
                () => type switch
                {
                    SimklType.Movie => Library(movies: rows),
                    SimklType.Show => Library(shows: rows),
                    _ => Library(anime: rows),
                },
                ct);
        }

        public Task<SimklResult<SimklLibrary>> GetLibraryChangesAsync(Guid userId, string token, string dateFrom, CancellationToken ct)
            => AnswerAsync("changes:" + dateFrom, userId, () => Changes, ct);

        public Task<SimklResult<SimklLibrary>> GetLibraryIdsAsync(Guid userId, string token, CancellationToken ct)
            => AnswerAsync("ids", userId, () => Ids, ct);

        public Task<SimklResult<SimklLibrary>> GetRatingChangesAsync(Guid userId, string token, string dateFrom, CancellationToken ct)
            => AnswerAsync("ratings:" + dateFrom, userId, () => Ratings, ct);

        public Task<SimklResult<long>> GetAccountIdAsync(Guid userId, string token, CancellationToken ct)
            => AnswerAsync("account", userId, () => AccountId, ct);

        public Task<SimklResult<SimklDetail>> GetDetailAsync(SimklType type, long simklId, CancellationToken ct)
            => AnswerAsync($"detail:{type}:{simklId}", null, () => Details(type, simklId), ct);

        public Task<SimklResult<IReadOnlyList<SimklTrendingItem>>> GetTrendingAsync(SimklType type, string? etag, CancellationToken ct)
            => throw new NotSupportedException();

        private async Task<SimklResult<T>> AnswerAsync<T>(string call, Guid? userId, Func<T> answer, CancellationToken ct)
        {
            Calls.Enqueue(call);
            if (_blocks.TryGetValue(call, out var block))
            {
                try
                {
                    await block.Task.WaitAsync(ct);
                }
                catch (OperationCanceledException)
                {
                    Cancelled = true;
                    throw;
                }
            }

            if (Crash is not null)
            {
                throw Crash;
            }

            if (Failures.TryGetValue(call, out var failure))
            {
                return new SimklResult<T>(failure.Outcome, RetryAfter: failure.RetryAfter);
            }

            return userId is not null && userId == FailingUser
                ? new SimklResult<T>(SimklOutcome.Failed)
                : new SimklResult<T>(SimklOutcome.Ok, answer());
        }
    }
}
