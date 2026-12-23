using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Jellyfin.Plugin.JellyfinHelper.Services.Simkl;
using Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Simkl;

/// <summary>Saved SIMKL history on disk and the watched-title lookup built from it.</summary>
public sealed class SimklHistoryStoreTests : IDisposable
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly DateTime Now = new(2026, 12, 22, 12, 0, 0, DateTimeKind.Utc);

    private readonly string _root = Path.Join(Path.GetTempPath(), "opencode", "simkl-history-" + Guid.NewGuid().ToString("N"));
    private readonly Guid _user = Guid.NewGuid();
    private readonly Clock _clock = new();
    private bool _enabled = true;

    private string Folder => Path.Join(_root, "simkl-history-v1");

    private string UserFile => Path.Join(Folder, _user.ToString("N") + ".json");

    [Fact]
    public async Task SavedHistorySurvivesARestart()
    {
        var saved = History() with { RetryAfterUtc = Now.AddHours(1), LoginMissingSinceUtc = Now.AddDays(-1) };
        await Store().SaveAsync(_user, saved, CancellationToken.None);

        var loaded = Store().Get(_user);

        Assert.NotNull(loaded);
        Assert.Equal(saved.Items, loaded.Items);
        Assert.Equal(saved with { Items = loaded.Items }, loaded);
        Assert.Equal(DateTimeKind.Utc, loaded.LastCheckedAtUtc.Kind);
        Assert.True(File.Exists(UserFile));
    }

    [Fact]
    public void UnknownUserHasNoHistory()
    {
        Assert.Null(Store().Get(_user));
        Assert.Same(SimklWatchedSet.Empty, Watched(Store()));
    }

    [Theory]
    [InlineData("not json")]
    [InlineData("null")]
    [InlineData("{}")]
    [InlineData("""{"Version":1,"Items":null}""")]
    [InlineData("""{"Version":1,"TokenFingerprint":"a","ActivitiesJson":"{}","Items":[null]}""")]
    [InlineData("""{"Version":1,"TokenFingerprint":"a","ActivitiesJson":"{}","Items":[{"Status":null}]}""")]
    [InlineData("""{"Version":2,"TokenFingerprint":"a","ActivitiesJson":"{}","Items":[]}""")]
    public void CorruptOrForeignVersionFileIsNoHistoryAndIsLeftAlone(string content)
    {
        Directory.CreateDirectory(Folder);
        File.WriteAllText(UserFile, content);
        var store = Store();

        Assert.Null(store.Get(_user));
        Assert.True(store.TryGet(_user, out var history));
        Assert.Null(history);
        Assert.Same(SimklWatchedSet.Empty, Watched(store));
        Assert.Equal(content, File.ReadAllText(UserFile));
    }

    [Fact]
    public async Task UnreadableFileIsNotRememberedAsNoHistory()
    {
        // A directory in the file's place makes the read fail without the file being absent.
        Directory.CreateDirectory(UserFile);
        var store = Store();
        Assert.Null(store.Get(_user));
        Assert.False(store.TryGet(_user, out _));
        Assert.Same(SimklWatchedSet.Empty, Watched(store));

        Directory.Delete(UserFile);
        await Store().SaveAsync(_user, History(), CancellationToken.None);

        Assert.True(store.TryGet(_user, out var history));
        Assert.NotNull(history);
        Assert.NotNull(store.Get(_user));
        Assert.True(Watched(store).Contains(603, "movie", null, 0));
    }

    [Fact]
    public async Task UsersAreIsolated()
    {
        var other = Guid.NewGuid();
        var store = Store();
        await store.SaveAsync(_user, History(603), CancellationToken.None);
        await store.SaveAsync(other, History(604), CancellationToken.None);

        store.Delete(other);

        Assert.True(Watched(store).Contains(603, "movie", null, 0));
        Assert.False(Watched(store).Contains(604, "movie", null, 0));
        Assert.Same(SimklWatchedSet.Empty, ((ISimklWatchedTitles)store).Get(other));
    }

    [Fact]
    public async Task SwitchingSimklOffStopsHidingAtOnce()
    {
        var store = Store();
        await store.SaveAsync(_user, History(), CancellationToken.None);
        Assert.True(Watched(store).Contains(603, "movie", null, 0));

        _enabled = false;
        Assert.Same(SimklWatchedSet.Empty, Watched(store));
        Assert.NotNull(store.Get(_user));

        _enabled = true;
        Assert.True(Watched(store).Contains(603, "movie", null, 0));
    }

    [Fact]
    public async Task TitlesStayHiddenFor30DaysAfterTheLoginGoesMissing()
    {
        var store = Store();
        await store.SaveAsync(_user, History() with { LoginMissingSinceUtc = Now }, CancellationToken.None);

        _clock.Value = Now.AddDays(29);
        Assert.True(Watched(store).Contains(603, "movie", null, 0));

        _clock.Value = Now.AddDays(30);
        Assert.Same(SimklWatchedSet.Empty, Watched(store));
    }

    [Fact]
    public async Task DeleteRemovesTheFileAndTheMemoryCopy()
    {
        var store = Store();
        await store.SaveAsync(_user, History(), CancellationToken.None);

        store.Delete(_user);
        store.Delete(_user);

        Assert.False(File.Exists(UserFile));
        Assert.Null(store.Get(_user));
        Assert.Same(SimklWatchedSet.Empty, Watched(store));
    }

    [Fact]
    public async Task SecondGetDoesNotReadTheDisk()
    {
        await Store().SaveAsync(_user, History(), CancellationToken.None);
        var store = Store();
        var first = Watched(store);
        File.WriteAllText(UserFile, "changed behind the store's back");

        Assert.Same(first, Watched(store));
        Assert.NotNull(store.Get(_user));
    }

    [Fact]
    public async Task WatchedSetIsRebuiltOnlyWhenTheRevisionOrAccountChanges()
    {
        var store = Store();
        await store.SaveAsync(_user, History(), CancellationToken.None);
        var first = Watched(store);

        await store.SaveAsync(_user, History() with { LastCheckedAtUtc = Now.AddHours(1) }, CancellationToken.None);
        Assert.Same(first, Watched(store));

        await store.SaveAsync(_user, History(604) with { Revision = 2 }, CancellationToken.None);
        Assert.True(Watched(store).Contains(604, "movie", null, 0));

        await store.SaveAsync(_user, History(605) with { Revision = 2, AccountId = 8 }, CancellationToken.None);
        Assert.True(Watched(store).Contains(605, "movie", null, 0));
    }

    [Fact]
    public async Task HelperDataCleanupAlsoDropsTheMemoryCopy()
    {
        var store = Store();
        await store.SaveAsync(_user, History(), CancellationToken.None);
        Assert.True(Watched(store).Contains(603, "movie", null, 0));

        new PluginDataCleaner(NullLogger.Instance).Clean(_root, null, null, _root);

        Assert.False(File.Exists(UserFile));
        Assert.Same(SimklWatchedSet.Empty, Watched(store));
        Assert.Null(store.Get(_user));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task DeleteDuringASaveLeavesNoHistory(bool withASecondSaveQueued)
    {
        var write = new PausedWrite(pauseAfterWriting: false);
        var store = Store(write);
        var saves = new List<Task> { store.SaveAsync(_user, History(), TestContext.Current.CancellationToken) };
        if (withASecondSaveQueued)
        {
            saves.Add(store.SaveAsync(_user, History(604), TestContext.Current.CancellationToken));
        }

        var delete = StartUntilDoneOrBlocked(() => store.Delete(_user));
        write.Release();
        await Task.WhenAll(saves).WaitAsync(Timeout, TestContext.Current.CancellationToken);
        Assert.True(delete.Join(Timeout));

        Assert.False(File.Exists(UserFile));
        Assert.Null(store.Get(_user));
    }

    [Fact]
    public async Task OverlappingSavesLeaveDiskAndMemoryOnTheLaterOne()
    {
        var write = new PausedWrite(pauseAfterWriting: true);
        var store = Store(write);
        var first = store.SaveAsync(_user, History(603), TestContext.Current.CancellationToken);
        await write.Paused.WaitAsync(Timeout, TestContext.Current.CancellationToken);

        var second = store.SaveAsync(_user, History(604), TestContext.Current.CancellationToken);

        // A save that did not wait for the first one has already reached the writer; let it finish first.
        if (write.Calls > 1)
        {
            await second;
        }

        write.Release();
        await Task.WhenAll(first, second).WaitAsync(Timeout, TestContext.Current.CancellationToken);

        Assert.Equal(604, Assert.Single(store.Get(_user)!.Items).TmdbId);
        Assert.Equal(604, Assert.Single(Store().Get(_user)!.Items).TmdbId);
    }

    [Fact]
    public async Task ASaveInFlightBlocksNeitherOtherUsersNorReads()
    {
        await Store().SaveAsync(_user, History(603), TestContext.Current.CancellationToken);
        var write = new PausedWrite(pauseAfterWriting: false);
        var store = Store(write);
        var pending = store.SaveAsync(_user, History(604), TestContext.Current.CancellationToken);

        await store.SaveAsync(Guid.NewGuid(), History(605), TestContext.Current.CancellationToken).WaitAsync(Timeout, TestContext.Current.CancellationToken);
        Assert.True(Watched(store).Contains(603, "movie", null, 0));
        Assert.False(pending.IsCompleted);

        write.Release();
        await pending.WaitAsync(Timeout, TestContext.Current.CancellationToken);
    }

    [Fact]
    public async Task CancelledSaveKeepsThePreviousHistoryAndReleasesTheUser()
    {
        await Store().SaveAsync(_user, History(603), TestContext.Current.CancellationToken);
        var write = new PausedWrite(pauseAfterWriting: false);
        var store = Store(write);
        using var cancel = new CancellationTokenSource();
        var pending = store.SaveAsync(_user, History(604), cancel.Token);

        await cancel.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending.WaitAsync(Timeout, TestContext.Current.CancellationToken));

        Assert.Equal(603, Assert.Single(store.Get(_user)!.Items).TmdbId);
        Assert.Equal(603, Assert.Single(Store().Get(_user)!.Items).TmdbId);
        await store.SaveAsync(_user, History(605), TestContext.Current.CancellationToken).WaitAsync(Timeout, TestContext.Current.CancellationToken);
        Assert.Equal(605, Assert.Single(store.Get(_user)!.Items).TmdbId);
    }

    public void Dispose()
    {
        if (Directory.Exists(_root))
        {
            Directory.Delete(_root, recursive: true);
        }
    }

    private static SimklHistory History(int tmdb = 603) => new(
        SimklHistory.CurrentVersion,
        7,
        "fingerprint",
        """{"all":"2026-12-22T12:00:00Z"}""",
        Now,
        null,
        null,
        1,
        [new SimklHistoryItem(1, SimklType.Movie, null, "completed", 8, Now.AddDays(-3), tmdb, 0, "tt" + tmdb.ToString(CultureInfo.InvariantCulture), true)]);

    // Runs a call on its own thread and returns once it has finished or is waiting for something.
    private static Thread StartUntilDoneOrBlocked(Action action)
    {
        var thread = new Thread(() => action()) { IsBackground = true };
        thread.Start();
        Assert.True(SpinWait.SpinUntil(() => !thread.IsAlive || (thread.ThreadState & ThreadState.WaitSleepJoin) != 0, Timeout));
        return thread;
    }

    private SimklHistoryStore Store() => new(
        Folder,
        () => _enabled,
        _clock,
        TestMockFactory.CreatePluginLogService(),
        NullLogger<SimklHistoryStore>.Instance);

    private SimklHistoryStore Store(PausedWrite write) => new(
        Folder,
        () => _enabled,
        _clock,
        TestMockFactory.CreatePluginLogService(),
        NullLogger<SimklHistoryStore>.Instance)
    {
        WriteFile = write.WriteAsync,
    };

    private SimklWatchedSet Watched(SimklHistoryStore store) => ((ISimklWatchedTitles)store).Get(_user);

    // Holds the first write, before or after it reaches the disk, until released. Later writes pass.
    private sealed class PausedWrite(bool pauseAfterWriting)
    {
        private readonly TaskCompletionSource _paused = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private readonly TaskCompletionSource _released = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _calls;

        public Task Paused => _paused.Task;

        public int Calls => Volatile.Read(ref _calls);

        public void Release() => _released.TrySetResult();

        public async Task WriteAsync(string path, string contents, CancellationToken ct)
        {
            var first = Interlocked.Increment(ref _calls) == 1;
            if (first && !pauseAfterWriting)
            {
                await PauseAsync(ct);
            }

            await AtomicFile.WriteAllTextAsync(path, contents, cancellationToken: ct);
            if (first && pauseAfterWriting)
            {
                await PauseAsync(ct);
            }
        }

        private Task PauseAsync(CancellationToken ct)
        {
            _paused.TrySetResult();
            return _released.Task.WaitAsync(ct);
        }
    }

    private sealed class Clock : TimeProvider
    {
        public DateTime Value { get; set; } = Now;

        public override DateTimeOffset GetUtcNow() => new(Value);
    }
}
