using System.Collections.ObjectModel;
using Jellyfin.Data;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using Jellyfin.Plugin.JellyfinHelper.Configuration;
using Jellyfin.Plugin.JellyfinHelper.Services.ConfigAccess;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.Training;
using Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.WatchHistory;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Entities.Movies;
using MediaBrowser.Controller.Entities.TV;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Controller.Session;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Recommendation.WatchHistory;

public sealed class WatchHistoryServiceTests
{
    [Fact]
    public void PublishedNativeWatermarkRequiresDurableOriginalAndNeverBorrowsFutureState()
    {
        var directory = Path.Join(Path.GetTempPath(), "opencode", "review89-native-watermark-" + Guid.NewGuid().ToString("N"));
        var path = Path.Join(directory, "completions.json");
        var user = CreateTestUser("native snapshot owner");
        _mockUserManager.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var clock = new NativeCompletionClock { Now = DateTime.UtcNow.AddMinutes(-2) };
        try
        {
            using var service = NativeService(new Mock<ISessionManager>(), path);
            service.CompletionClock = clock;
            IWatchHistoryService source = service;
            Assert.Null(source.GetPublishedCompletionBaseline(user.Id, clock.Now));
            var baseline = service.CaptureCompletionBaseline(user.Id)!.Value;
            service.WriteCompletions = (_, _) => throw new IOException("snapshot reads must not persist");
            Assert.Equal(baseline, source.GetPublishedCompletionBaseline(user.Id, clock.Now));
            Assert.Null(source.GetPublishedCompletionBaseline(user.Id, clock.Now.AddSeconds(-1)));
            Assert.Null(source.GetPublishedCompletionBaseline(user.Id, clock.Now.AddSeconds(1)));
            Assert.Null(source.GetPublishedCompletionBaseline(Guid.Empty, clock.Now));
            Assert.Null(source.GetPublishedCompletionBaseline(user.Id, DateTime.SpecifyKind(clock.Now, DateTimeKind.Unspecified)));
            var originalAt = clock.Now;
            service.WriteCompletions = (target, text) =>
            {
                clock.Now = clock.Now.AddSeconds(1);
                Jellyfin.Plugin.JellyfinHelper.Services.Common.AtomicFile.WriteAllText(target, text);
            };
            Assert.NotNull(service.CaptureCompletionBaseline(user.Id));
            Assert.Null(source.GetPublishedCompletionBaseline(user.Id, originalAt));
            Assert.Equal(baseline, source.GetPublishedCompletionBaseline(user.Id, clock.Now));
            clock.Now = originalAt.AddSeconds(-1);
            Assert.Null(source.GetPublishedCompletionBaseline(user.Id, clock.Now));
            service.Dispose();
            Assert.Null(source.GetPublishedCompletionBaseline(user.Id, clock.Now.AddSeconds(1)));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task IdentityConfirmationDoesNotWaitForNativePublicationIoOrUpgradeUnknownOriginalProof()
    {
        var directory = Path.Join(Path.GetTempPath(), "opencode", "review89-native-watermark-" + Guid.NewGuid().ToString("N"));
        var path = Path.Join(directory, "completions.json");
        var user = CreateTestUser("native snapshot owner");
        _mockUserManager.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var clock = new NativeCompletionClock { Now = DateTime.UtcNow.AddMinutes(-2) };
        using var service = NativeService(new Mock<ISessionManager>(), path);
        service.CompletionClock = clock;
        service.CaptureCompletionBaseline(user.Id);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using var release = new ManualResetEventSlim();
        service.WriteCompletions = (target, text) =>
        {
            entered.TrySetResult();
            Assert.True(release.Wait(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
            Jellyfin.Plugin.JellyfinHelper.Services.Common.AtomicFile.WriteAllText(target, text);
        };
        using var store = new Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery.DiscoveryFeedbackStore(_mockPluginLog.Object,
            Mock.Of<ILogger<Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery.DiscoveryFeedbackStore>>(), Path.Join(directory, "feedback")) { CompletionHistory = service, ReceiptTimeProvider = clock };
        var publication = Task.Run(() => service.CaptureCompletionBaseline(user.Id), TestContext.Current.CancellationToken);
        Task<bool>? confirmation = null;
        try
        {
            await entered.Task.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            confirmation = Task.Run(() => store.RecordRequestedAsync(user.Id, 700, "movie", TestContext.Current.CancellationToken), TestContext.Current.CancellationToken);
            Assert.True(await confirmation.WaitAsync(TimeSpan.FromSeconds(5), TestContext.Current.CancellationToken));
            Assert.Null(((IWatchHistoryService)service).GetPublishedCompletionBaseline(user.Id, clock.Now));
            Assert.Contains((700, "movie"), store.GetRequestedItems(user.Id));
            release.Set();
            Assert.NotNull(await publication.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken));
            Assert.NotNull(((IWatchHistoryService)service).GetPublishedCompletionBaseline(user.Id, clock.Now));
            Assert.Null(Assert.Single(store.LoadForUser(user.Id)!.Entries).RequestCompletionBaseline);
            clock.Now = clock.Now.AddSeconds(1);
            Assert.True(await store.RecordRequestedAsync(user.Id, 700, "movie", TestContext.Current.CancellationToken));
            Assert.Null(Assert.Single(store.LoadForUser(user.Id)!.Entries).RequestCompletionBaseline);
        }
        finally
        {
            release.Set();
            await publication.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            if (confirmation is not null) await confirmation.WaitAsync(TimeSpan.FromSeconds(30), TestContext.Current.CancellationToken);
            store.Dispose();
            service.Dispose();
            Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void PublishedNativeWatermarkDoesNotReadUnknownColdJournals(bool unavailable)
    {
        var directory = Path.Join(Path.GetTempPath(), "opencode", "review89-native-watermark-" + Guid.NewGuid().ToString("N"));
        var path = Path.Join(directory, "completions.json");
        Directory.CreateDirectory(directory);
        File.WriteAllText(path, "{");
        FileStream? locked = unavailable ? new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None) : null;
        try
        {
            using var service = NativeService(new Mock<ISessionManager>(), path);
            service.WriteCompletions = (_, _) => throw new IOException("unknown snapshot must not persist");
            Assert.Null(((IWatchHistoryService)service).GetPublishedCompletionBaseline(Guid.NewGuid(), DateTime.UtcNow));
        }
        finally
        {
            locked?.Dispose();
            Assert.Equal("{", File.ReadAllText(path));
            Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void ColdAbsentNativeJournalAdoptsRestoredOriginalBeforePublication(bool missingParent, bool readEpochBeforeRestore)
    {
        var directory = Path.Join(Path.GetTempPath(), "opencode", "review86-native-" + Guid.NewGuid().ToString("N"));
        var path = Path.Join(directory, "completions.json");
        var parked = directory + "-parked";
        var user = CreateTestUser("restored owner");
        _mockUserManager.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var item = new Movie { Id = Guid.NewGuid(), RunTimeTicks = 100 };
        var clock = new NativeCompletionClock { Now = DateTime.UtcNow.AddHours(-2) };
        try
        {
            var sessions = new Mock<ISessionManager>();
            using var original = NativeService(sessions, path);
            original.CompletionClock = clock;
            var baseline = original.CaptureCompletionBaseline(user.Id)!.Value;
            Stop(sessions, new PlaybackStopEventArgs { Item = item, Users = [user], PlayedToCompletion = true, PlaybackPositionTicks = 95 });
            var contents = File.ReadAllText(path);
            if (missingParent) Directory.Move(directory, parked);
            else File.Move(path, path + ".parked");
            using var cold = new WatchHistoryService(_mockLibraryManager.Object, _mockConfigService.Object, _mockUserManager.Object, _mockUserDataManager.Object,
                _mockPluginLog.Object, _mockLogger.Object, completionContext: (null, new Mock<ISessionManager>().Object, path)) { CompletionClock = clock };
            if (readEpochBeforeRestore) _ = cold.GetCompletionSourceEpoch();
            if (missingParent) Directory.Move(parked, directory);
            else File.Move(path + ".parked", path);
            Assert.Equal((baseline.Epoch, 1L), cold.CaptureCompletionBaseline(user.Id));
            Assert.Equal(clock.Now, NativeRow(cold, user, item).ConfirmedCompletedAtUtc);
            Assert.Equal(contents, File.ReadAllText(path));
        }
        finally
        {
            if (Directory.Exists(parked)) Directory.Move(parked, directory);
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void ColdAbsentNativeJournalPreservesMalformedReturnedBytes()
    {
        var directory = Path.Join(Path.GetTempPath(), "opencode", "review86-native-" + Guid.NewGuid().ToString("N"));
        var path = Path.Join(directory, "completions.json");
        var user = CreateTestUser("restored owner");
        _mockUserManager.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        try
        {
            using var cold = NativeService(new Mock<ISessionManager>(), path);
            File.WriteAllText(path, "{");
            Assert.Null(cold.CaptureCompletionBaseline(user.Id));
            Assert.Equal("{", File.ReadAllText(path));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Fact]
    public void ColdAbsentNativeJournalRetriesUnavailableReturnedOriginalWithoutOverwritingIt()
    {
        var directory = Path.Join(Path.GetTempPath(), "opencode", "review86-native-" + Guid.NewGuid().ToString("N"));
        var path = Path.Join(directory, "completions.json");
        var user = CreateTestUser("restored owner");
        _mockUserManager.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        try
        {
            using var original = NativeService(new Mock<ISessionManager>(), path);
            var baseline = original.CaptureCompletionBaseline(user.Id)!.Value;
            var contents = File.ReadAllText(path);
            File.Move(path, path + ".parked");
            using var cold = NativeService(new Mock<ISessionManager>(), path);
            File.Move(path + ".parked", path);
            using (var locked = new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                Assert.Null(cold.CaptureCompletionBaseline(user.Id));
            }

            Assert.Equal(contents, File.ReadAllText(path));
            Assert.Equal(baseline, cold.CaptureCompletionBaseline(user.Id));
        }
        finally
        {
            Directory.Delete(directory, true);
        }
    }

    [Theory]
    [InlineData(false, 95L, 100L)]
    [InlineData(true, null, 100L)]
    [InlineData(true, 95L, null)]
    [InlineData(true, 1L, 100L)]
    [InlineData(true, 89L, 100L)]
    public void NativeCompletionRejectsPartialOrAssumedStops(bool completed, long? position, long? runtime)
    {
        var path = Path.Join(Path.GetTempPath(), "jfh-native-" + Guid.NewGuid().ToString("N"), "completions.json");
        var sessions = new Mock<ISessionManager>();
        var user = CreateTestUser("native owner");
        _mockUserManager.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var movie = new Movie { Id = Guid.NewGuid(), RunTimeTicks = runtime };
        try
        {
            using var service = NativeService(sessions, path);
            Assert.NotNull(service.CaptureCompletionBaseline(user.Id));
            Stop(sessions, new PlaybackStopEventArgs { Item = movie, Users = [user], PlayedToCompletion = completed, PlaybackPositionTicks = position });
            Assert.Null(NativeRow(service, user, movie).ConfirmedCompletedAtUtc);
            Assert.Equal(0, service.CaptureCompletionBaseline(user.Id)!.Value.Sequence);
        }
        finally
        {
            if (Directory.Exists(Path.GetDirectoryName(path))) Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void NativeCompletionPersistsOriginalStopProofAndPartialReplayCannotRenewIt(bool episode)
    {
        var path = Path.Join(Path.GetTempPath(), "jfh-native-" + Guid.NewGuid().ToString("N"), "completions.json");
        var sessions = new Mock<ISessionManager>();
        var user = CreateTestUser("native owner");
        _mockUserManager.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        BaseItem item = episode ? new Episode { Id = Guid.NewGuid(), RunTimeTicks = 100 } : new Movie { Id = Guid.NewGuid(), RunTimeTicks = 100 };
        var clock = new NativeCompletionClock { Now = DateTime.UtcNow.AddHours(-2) };
        try
        {
            using var service = NativeService(sessions, path);
            service.CompletionClock = clock;
            var baseline = service.CaptureCompletionBaseline(user.Id)!.Value;
            var observed = clock.Now;
            var stopped = new PlaybackStopEventArgs { Item = item, Users = [user], PlayedToCompletion = true, PlaybackPositionTicks = 95 };
            Stop(sessions, stopped);
            var row = NativeRow(service, user, item);
            Assert.Equal(observed, row.ConfirmedCompletedAtUtc);
            Assert.Equal(baseline.Epoch, row.CompletionEpoch);
            Assert.True(row.CompletionSequence > baseline.Sequence);
            clock.Now = clock.Now.AddHours(1);
            sessions.Raise(manager => manager.PlaybackStopped += null, stopped);
            Assert.Equal(row.CompletionSequence, NativeRow(service, user, item).CompletionSequence);
            Stop(sessions, new PlaybackStopEventArgs { Item = item, Users = [user], PlayedToCompletion = false, PlaybackPositionTicks = 10 });
            Assert.Equal(observed, NativeRow(service, user, item).ConfirmedCompletedAtUtc);
            using var restarted = NativeService(new Mock<ISessionManager>(), path);
            Assert.Equal(observed, NativeRow(restarted, user, item).ConfirmedCompletedAtUtc);
            Assert.Equal(row.CompletionSequence, NativeRow(restarted, user, item).CompletionSequence);
            Assert.Equal(observed, row.CopyPlaybackHistory().ConfirmedCompletion!.Value.CompletedAtUtc);
            Assert.Equal(row.CompletionEpoch, System.Text.Json.JsonSerializer.Deserialize<WatchedItemInfo>(System.Text.Json.JsonSerializer.Serialize(row))!.CompletionEpoch);
            service.Dispose();
            sessions.VerifyRemove(manager => manager.PlaybackStopped -= It.IsAny<EventHandler<PlaybackStopEventArgs>>(), Times.Once);
        }
        finally
        {
            if (Directory.Exists(Path.GetDirectoryName(path))) Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void NativeCompletionWriteFailureRetainsOriginalTimeAndClockRollbackFailsClosed()
    {
        var path = Path.Join(Path.GetTempPath(), "jfh-native-" + Guid.NewGuid().ToString("N"), "completions.json");
        var sessions = new Mock<ISessionManager>();
        var user = CreateTestUser("native owner");
        _mockUserManager.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var item = new Movie { Id = Guid.NewGuid(), RunTimeTicks = 100 };
        var clock = new NativeCompletionClock { Now = DateTime.UtcNow.AddHours(-2) };
        try
        {
            using var service = NativeService(sessions, path);
            service.CompletionClock = clock;
            service.CaptureCompletionBaseline(user.Id);
            var observed = clock.Now;
            service.WriteCompletions = (_, _) => throw new IOException("offline");
            Stop(sessions, new PlaybackStopEventArgs { Item = item, Users = [user], PlayedToCompletion = true, PlaybackPositionTicks = 95 });
            Assert.Null(NativeRow(service, user, item).ConfirmedCompletion);
            using var incompleteRestart = NativeService(new Mock<ISessionManager>(), path);
            Assert.Null(NativeRow(incompleteRestart, user, item).ConfirmedCompletion);
            clock.Now = clock.Now.AddHours(1);
            service.WriteCompletions = (target, text) => Jellyfin.Plugin.JellyfinHelper.Services.Common.AtomicFile.WriteAllText(target, text);
            var baseline = service.CaptureCompletionBaseline(user.Id)!.Value;
            Assert.Equal(observed, NativeRow(service, user, item).ConfirmedCompletedAtUtc);
            clock.Now = observed.AddHours(-1);
            Assert.Null(service.CaptureCompletionBaseline(user.Id));
            Stop(sessions, new PlaybackStopEventArgs { Item = item, Users = [user], PlayedToCompletion = true, PlaybackPositionTicks = 99 });
            Assert.Null(NativeRow(service, user, item).ConfirmedCompletion);
            clock.Now = observed.AddHours(2);
            var recovered = service.CaptureCompletionBaseline(user.Id)!.Value;
            Assert.NotEqual(baseline.Epoch, recovered.Epoch);
            Assert.Equal(0, recovered.Sequence);
            Assert.Equal(observed, NativeRow(service, user, item).ConfirmedCompletedAtUtc);
            Assert.Null(NativeRow(service, user, item).ConfirmedCompletion);
        }
        finally
        {
            if (Directory.Exists(Path.GetDirectoryName(path))) Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void FailedPendingCompletionLatchesRollbackBeforeRetryCanRepublishOldEpoch()
    {
        var path = Path.Join(Path.GetTempPath(), "jfh-native-" + Guid.NewGuid().ToString("N"), "completions.json");
        var sessions = new Mock<ISessionManager>();
        var user = CreateTestUser("native owner");
        _mockUserManager.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var item = new Movie { Id = Guid.NewGuid(), RunTimeTicks = 100 };
        var clock = new NativeCompletionClock { Now = DateTime.UtcNow.AddHours(-2) };
        try
        {
            using var service = NativeService(sessions, path);
            service.CompletionClock = clock;
            var baseline = Assert.IsType<(Guid Epoch, long Sequence)>(service.CaptureCompletionBaseline(user.Id));
            clock.Now = clock.Now.AddSeconds(1);
            var originalAt = clock.Now;
            service.WriteCompletions = (_, _) => throw new IOException("offline");
            Stop(sessions, new PlaybackStopEventArgs { Item = item, Users = [user], PlayedToCompletion = true, PlaybackPositionTicks = 95 });
            clock.Now = originalAt.AddSeconds(-1);
            Assert.Null(service.CaptureCompletionBaseline(user.Id));
            clock.Now = originalAt.AddSeconds(1);
            service.WriteCompletions = (target, text) => Jellyfin.Plugin.JellyfinHelper.Services.Common.AtomicFile.WriteAllText(target, text);
            var recovered = Assert.IsType<(Guid Epoch, long Sequence)>(service.CaptureCompletionBaseline(user.Id));
            Assert.NotEqual(baseline.Epoch, recovered.Epoch);
            Assert.Equal(0, recovered.Sequence);
            Assert.Equal(originalAt, NativeRow(service, user, item).ConfirmedCompletedAtUtc);
            Assert.Null(NativeRow(service, user, item).ConfirmedCompletion);
            using var restarted = NativeService(new Mock<ISessionManager>(), path);
            Assert.Null(NativeRow(restarted, user, item).ConfirmedCompletion);
        }
        finally
        {
            if (Directory.Exists(Path.GetDirectoryName(path))) Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void ExpiredAbandonedStartsReleaseTheSameBoundedCapacityForAnotherOwner()
    {
        var path = Path.Join(Path.GetTempPath(), "jfh-native-" + Guid.NewGuid().ToString("N"), "completions.json");
        var sessions = new Mock<ISessionManager>();
        var user = CreateTestUser("abandoned owner");
        var other = CreateTestUser("next owner");
        _mockUserManager.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        _mockUserManager.Setup(manager => manager.GetUserById(other.Id)).Returns(other);
        var item = new Movie { Id = Guid.NewGuid(), RunTimeTicks = 100 };
        var clock = new NativeCompletionClock { Now = DateTime.UtcNow.AddDays(-3) };
        try
        {
            using var service = NativeService(sessions, path);
            service.CompletionClock = clock;
            for (var index = 0; index < 1023; index++)
                sessions.Raise(manager => manager.PlaybackStart += null, new PlaybackProgressEventArgs { Item = item, Users = [user], PlaySessionId = index.ToString(System.Globalization.CultureInfo.InvariantCulture) });
            sessions.Raise(manager => manager.PlaybackStart += null, new PlaybackProgressEventArgs { Item = item, Users = [user, other], PlaySessionId = "last-slot" });
            sessions.Raise(manager => manager.PlaybackStopped += null, new PlaybackStopEventArgs { Item = item, Users = [other], PlaySessionId = "last-slot", PlayedToCompletion = true, PlaybackPositionTicks = 95 });
            Assert.Null(NativeRow(service, other, item).ConfirmedCompletion);
            clock.Now = clock.Now.AddDays(2);
            Stop(sessions, new PlaybackStopEventArgs { Item = item, Users = [other], PlayedToCompletion = true, PlaybackPositionTicks = 95 });
            Assert.NotNull(NativeRow(service, other, item).ConfirmedCompletion);
        }
        finally
        {
            if (Directory.Exists(Path.GetDirectoryName(path))) Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void NativeCompletionIgnoresUnknownOwnersAndCorruptJournalsWithoutOverwritingThem()
    {
        var path = Path.Join(Path.GetTempPath(), "jfh-native-" + Guid.NewGuid().ToString("N"), "completions.json");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "{");
        var sessions = new Mock<ISessionManager>();
        var user = CreateTestUser("native owner");
        _mockUserManager.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        try
        {
            using var service = NativeService(sessions, path);
            Assert.Null(service.CaptureCompletionBaseline(user.Id));
            Stop(sessions, new PlaybackStopEventArgs { Item = new Movie { Id = Guid.NewGuid(), RunTimeTicks = 100 }, Users = [user], PlayedToCompletion = true, PlaybackPositionTicks = 95 });
            Assert.Equal("{", File.ReadAllText(path));
            Assert.Null(service.CaptureCompletionBaseline(Guid.NewGuid()));
        }
        finally
        {
            Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    private WatchHistoryService NativeService(Mock<ISessionManager> sessions, string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        return new(_mockLibraryManager.Object, _mockConfigService.Object, _mockUserManager.Object, _mockUserDataManager.Object,
            _mockPluginLog.Object, _mockLogger.Object, completionContext: (null, sessions.Object, path));
    }

    [Fact]
    public void NativeCompletionCaptureIsBoundedAndUnknownOwnersOrMediaCannotSupplyProof()
    {
        var path = Path.Join(Path.GetTempPath(), "jfh-native-" + Guid.NewGuid().ToString("N"), "completions.json");
        var sessions = new Mock<ISessionManager>();
        var user = CreateTestUser("native owner");
        var disabled = CreateDisabledTestUser("disabled owner");
        var mismatched = CreateTestUser("mismatched owner");
        _mockUserManager.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        _mockUserManager.Setup(manager => manager.GetUserById(disabled.Id)).Returns(disabled);
        _mockUserManager.Setup(manager => manager.GetUserById(mismatched.Id)).Returns(user);
        var clock = new NativeCompletionClock { Now = DateTime.UtcNow.AddHours(-1) };
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var service = new WatchHistoryService(_mockLibraryManager.Object, _mockConfigService.Object, _mockUserManager.Object, _mockUserDataManager.Object,
                _mockPluginLog.Object, _mockLogger.Object, completionContext: (null, sessions.Object, path)) { CompletionCapacity = 2, CompletionClock = clock };
            service.CaptureCompletionBaseline(user.Id);
            for (var index = 0; index < 5; index++)
            {
                Stop(sessions, new PlaybackStopEventArgs { Item = new Movie { Id = Guid.NewGuid(), RunTimeTicks = 100 }, Users = [user], PlayedToCompletion = true, PlaybackPositionTicks = 95 });
            }

            Stop(sessions, new PlaybackStopEventArgs { Item = new Movie { Id = Guid.NewGuid(), RunTimeTicks = 100 }, Users = [disabled, mismatched, CreateTestUser("unknown")], PlayedToCompletion = true, PlaybackPositionTicks = 95 });
            Assert.Null(service.CaptureCompletionBaseline(mismatched.Id));
            Stop(sessions, new PlaybackStopEventArgs { Item = new Folder { Id = Guid.NewGuid(), RunTimeTicks = 100 }, Users = [user], PlayedToCompletion = true, PlaybackPositionTicks = 95 });
            Assert.Equal(5, service.CaptureCompletionBaseline(user.Id)!.Value.Sequence);
            using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            Assert.Equal(2, json.RootElement.GetProperty("entries").GetArrayLength());
            service.Dispose();
            var persisted = File.ReadAllText(path);
            sessions.Raise(manager => manager.PlaybackStopped += null, new PlaybackStopEventArgs { Item = new Movie { Id = Guid.NewGuid(), RunTimeTicks = 100 }, Users = [user], PlayedToCompletion = true, PlaybackPositionTicks = 95 });
            Assert.Equal(persisted, File.ReadAllText(path));
        }
        finally
        {
            if (Directory.Exists(Path.GetDirectoryName(path))) Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    private WatchedItemInfo NativeRow(WatchHistoryService service, User user, BaseItem item)
    {
        _mockUserDataManager.Setup(manager => manager.GetUserData(user, item)).Returns(new UserItemData { Key = "played", Played = true, PlayCount = 2, LastPlayedDate = DateTime.UtcNow, PlaybackPositionTicks = 10 });
        return Assert.Single(service.BuildProfile(user, [item], [], collectionIds: []).WatchedItems);
    }

    private static void Stop(Mock<ISessionManager> sessions, PlaybackStopEventArgs args)
    {
        args.PlaySessionId ??= Guid.NewGuid().ToString("N");
        sessions.Raise(manager => manager.PlaybackStart += null, new PlaybackProgressEventArgs { Item = args.Item, Users = args.Users, PlaySessionId = args.PlaySessionId });
        sessions.Raise(manager => manager.PlaybackStopped += null, args);
    }

    [Fact]
    public void FailureToPublishNewCompletionDoesNotDiscardOlderDurableOrganicEvidence()
    {
        var path = Path.Join(Path.GetTempPath(), "jfh-native-" + Guid.NewGuid().ToString("N"), "completions.json");
        var sessions = new Mock<ISessionManager>();
        var user = CreateTestUser("native owner");
        _mockUserManager.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var first = new Movie { Id = Guid.NewGuid(), RunTimeTicks = 100 };
        var next = new Movie { Id = Guid.NewGuid(), RunTimeTicks = 100 };
        var clock = new NativeCompletionClock { Now = DateTime.UtcNow.AddHours(-2) };
        try
        {
            using var service = NativeService(sessions, path);
            service.CompletionClock = clock;
            Stop(sessions, new PlaybackStopEventArgs { Item = first, Users = [user], PlayedToCompletion = true, PlaybackPositionTicks = 95 });
            var original = NativeRow(service, user, first).ConfirmedCompletion!.Value;
            clock.Now = clock.Now.AddHours(1);
            service.WriteCompletions = (_, _) => throw new IOException("offline");
            Stop(sessions, new PlaybackStopEventArgs { Item = next, Users = [user], PlayedToCompletion = true, PlaybackPositionTicks = 95 });
            Assert.Equal(original, NativeRow(service, user, first).ConfirmedCompletion);
            Assert.Null(NativeRow(service, user, next).ConfirmedCompletion);
            Assert.Equal(original.Epoch, service.GetCompletionSourceEpoch());
            Assert.Null(service.CaptureCompletionBaseline(user.Id));
        }
        finally
        {
            if (Directory.Exists(Path.GetDirectoryName(path))) Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void ConfirmedOrganicCompletionWithoutPlaylistRemainsOrdinaryFittingAndEvaluationEvidence()
    {
        var path = Path.Join(Path.GetTempPath(), "jfh-native-" + Guid.NewGuid().ToString("N"), "completions.json");
        var sessions = new Mock<ISessionManager>();
        var user = CreateTestUser("native owner");
        _mockUserManager.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var item = new Movie { Id = Guid.NewGuid(), RunTimeTicks = 100, Genres = ["Drama"] };
        try
        {
            using var service = NativeService(sessions, path);
            Stop(sessions, new PlaybackStopEventArgs { Item = item, Users = [user], PlayedToCompletion = true, PlaybackPositionTicks = 95 });
            var row = NativeRow(service, user, item);
            var profile = new UserWatchProfile { UserId = user.Id, WatchedItems = [row] };
            var example = Assert.Single(TrainingDataBuilder.BuildExamples([], [profile], TestContext.Current.CancellationToken).Examples);
            Assert.True(example.IsObserved);
            Assert.False(example.HasRecommendationUtilityProof);
            Assert.Null(example.Choice);
            Assert.Equal(row.ConfirmedCompletedAtUtc, example.OutcomeAtUtc);
            Assert.Equal(row.LastPlayedDate, example.GeneratedAtUtc);
            Assert.Equal(row.LastPlayedDate, example.PredictionAtUtc);
            Assert.False(example.HasUnknownOutcomeAge);
            Assert.Single(Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring.TrainingMath.FilterEffectiveExamples([example], DateTime.UtcNow, .03));
            var capture = typeof(Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring.EnsembleAdmissionEvaluator).GetMethod("CaptureEvidence", System.Reflection.BindingFlags.Static | System.Reflection.BindingFlags.NonPublic)!;
            var evidence = (Array)capture.Invoke(null, [new[] { example }, DateTime.UtcNow])!;
            Assert.Single(evidence.Cast<object>());
        }
        finally
        {
            if (Directory.Exists(Path.GetDirectoryName(path))) Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void StopCapturedBeforeRequestCannotAcquirePostRequestSequenceDuringClockRollback()
    {
        var path = Path.Join(Path.GetTempPath(), "jfh-native-" + Guid.NewGuid().ToString("N"), "completions.json");
        var sessions = new Mock<ISessionManager>();
        var user = CreateTestUser("native owner");
        var item = new Movie { Id = Guid.NewGuid(), RunTimeTicks = 100 };
        var original = DateTime.UtcNow.AddHours(-1);
        var clock = new NativeCompletionClock { Now = original };
        var rollBack = false;
        (Guid Epoch, long Sequence)? requestBaseline = null;
        using var service = NativeService(sessions, path);
        service.CompletionClock = clock;
        _mockUserManager.Setup(manager => manager.GetUserById(user.Id)).Callback(() =>
        {
            if (rollBack)
            {
                rollBack = false;
                clock.Now = original.AddSeconds(30);
                requestBaseline = service.CaptureCompletionBaseline(user.Id);
            }
        }).Returns(user);
        try
        {
            service.CaptureCompletionBaseline(user.Id);
            clock.Now = original.AddMinutes(1);
            var args = new PlaybackStopEventArgs { Item = item, Users = [user], PlaySessionId = Guid.NewGuid().ToString("N"), PlayedToCompletion = true, PlaybackPositionTicks = 95 };
            sessions.Raise(manager => manager.PlaybackStart += null, new PlaybackProgressEventArgs { Item = item, Users = [user], PlaySessionId = args.PlaySessionId });
            rollBack = true;
            sessions.Raise(manager => manager.PlaybackStopped += null, args);
            Assert.NotNull(requestBaseline);
            Assert.Null(NativeRow(service, user, item).ConfirmedCompletion);
            clock.Now = original.AddMinutes(2);
            var recovered = service.CaptureCompletionBaseline(user.Id)!.Value;
            Assert.NotEqual(requestBaseline!.Value.Epoch, recovered.Epoch);
            Assert.Equal(0, recovered.Sequence);
            Assert.Null(NativeRow(service, user, item).ConfirmedCompletion);
        }
        finally
        {
            if (Directory.Exists(Path.GetDirectoryName(path))) Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AlternateVersionCompletionRequiresKnownActualMediaRuntime(bool actualRuntimeKnown)
    {
        var path = Path.Join(Path.GetTempPath(), "jfh-native-" + Guid.NewGuid().ToString("N"), "completions.json");
        var sessions = new Mock<ISessionManager>();
        var user = CreateTestUser("native owner");
        _mockUserManager.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var item = new Movie { Id = Guid.NewGuid(), RunTimeTicks = 1000 };
        try
        {
            using var service = NativeService(sessions, path);
            Stop(sessions, new PlaybackStopEventArgs { Item = item, Users = [user], PlayedToCompletion = true, PlaybackPositionTicks = 95, MediaSourceId = "opaque-alternate-version",
                MediaInfo = actualRuntimeKnown ? new MediaBrowser.Model.Dto.BaseItemDto { RunTimeTicks = 100 } : null });
            Assert.Equal(actualRuntimeKnown, NativeRow(service, user, item).ConfirmedCompletion.HasValue);
        }
        finally
        {
            if (Directory.Exists(Path.GetDirectoryName(path))) Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    private sealed class NativeCompletionClock : TimeProvider
    {
        internal DateTime Now { get; set; }
        public override DateTimeOffset GetUtcNow() => new(Now);
    }

    [Fact]
    public void PendingOriginalStopsPublishTogetherWithoutRenewingTheirObservedTimes()
    {
        var path = Path.Join(Path.GetTempPath(), "jfh-native-" + Guid.NewGuid().ToString("N"), "completions.json");
        var sessions = new Mock<ISessionManager>();
        var user = CreateTestUser("native owner");
        _mockUserManager.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var clock = new NativeCompletionClock { Now = DateTime.UtcNow.AddHours(-2) };
        var first = new Movie { Id = Guid.NewGuid(), RunTimeTicks = 100 };
        var second = new Movie { Id = Guid.NewGuid(), RunTimeTicks = 100 };
        try
        {
            using var service = NativeService(sessions, path);
            service.CompletionClock = clock;
            var baseline = service.CaptureCompletionBaseline(user.Id)!.Value;
            foreach (var item in new[] { first, second })
            {
                sessions.Raise(manager => manager.PlaybackStart += null, new PlaybackProgressEventArgs { Item = item, Users = [user], PlaySessionId = item.Id.ToString("N") });
            }

            service.WriteCompletions = (_, _) => throw new IOException("offline");
            var firstAt = clock.Now;
            sessions.Raise(manager => manager.PlaybackStopped += null, new PlaybackStopEventArgs { Item = first, Users = [user], PlaySessionId = first.Id.ToString("N"), PlayedToCompletion = true, PlaybackPositionTicks = 95 });
            clock.Now = clock.Now.AddMinutes(1);
            var secondAt = clock.Now;
            sessions.Raise(manager => manager.PlaybackStopped += null, new PlaybackStopEventArgs { Item = second, Users = [user], PlaySessionId = second.Id.ToString("N"), PlayedToCompletion = true, PlaybackPositionTicks = 95 });
            Assert.Null(service.CaptureCompletionBaseline(user.Id));
            Assert.Null(NativeRow(service, user, first).ConfirmedCompletion);
            Assert.Null(NativeRow(service, user, second).ConfirmedCompletion);
            clock.Now = clock.Now.AddHours(1);
            service.WriteCompletions = (target, text) => Jellyfin.Plugin.JellyfinHelper.Services.Common.AtomicFile.WriteAllText(target, text);
            var published = service.CaptureCompletionBaseline(user.Id)!.Value;
            Assert.Equal(baseline.Epoch, published.Epoch);
            Assert.Equal(2, published.Sequence);
            Assert.Equal(firstAt, NativeRow(service, user, first).ConfirmedCompletedAtUtc);
            Assert.Equal(secondAt, NativeRow(service, user, second).ConfirmedCompletedAtUtc);
            using var restarted = NativeService(new Mock<ISessionManager>(), path);
            Assert.Equal(secondAt, NativeRow(restarted, user, second).ConfirmedCompletedAtUtc);
        }
        finally
        {
            if (Directory.Exists(Path.GetDirectoryName(path))) Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void AnotherOwnersRequestDuringStopLookupDoesNotDiscardOrRenewOriginalStop()
    {
        var path = Path.Join(Path.GetTempPath(), "jfh-native-" + Guid.NewGuid().ToString("N"), "completions.json");
        var sessions = new Mock<ISessionManager>();
        var owner = CreateTestUser("native owner");
        var other = CreateTestUser("other owner");
        var item = new Movie { Id = Guid.NewGuid(), RunTimeTicks = 100 };
        var observed = DateTime.UtcNow.AddHours(-1);
        var clock = new NativeCompletionClock { Now = observed };
        var captureRequest = false;
        (Guid Epoch, long Sequence)? request = null;
        using var service = NativeService(sessions, path);
        service.CompletionClock = clock;
        _mockUserManager.Setup(manager => manager.GetUserById(other.Id)).Returns(other);
        _mockUserManager.Setup(manager => manager.GetUserById(owner.Id)).Callback(() =>
        {
            if (!captureRequest) return;
            captureRequest = false;
            clock.Now = observed.AddSeconds(1);
            request = service.CaptureCompletionBaseline(other.Id);
        }).Returns(owner);
        try
        {
            service.CaptureCompletionBaseline(owner.Id);
            var session = Guid.NewGuid().ToString("N");
            sessions.Raise(manager => manager.PlaybackStart += null, new PlaybackProgressEventArgs { Item = item, Users = [owner], PlaySessionId = session });
            captureRequest = true;
            sessions.Raise(manager => manager.PlaybackStopped += null, new PlaybackStopEventArgs { Item = item, Users = [owner], PlaySessionId = session, PlayedToCompletion = true, PlaybackPositionTicks = 95 });
            Assert.NotNull(request);
            var completion = NativeRow(service, owner, item).ConfirmedCompletion!.Value;
            Assert.Equal(observed, completion.CompletedAtUtc);
            Assert.Equal(request.Value.Epoch, completion.Epoch);
            Assert.True(completion.CompletedAtUtc < clock.Now);
            Assert.Equal(observed.AddSeconds(1), System.Text.Json.JsonDocument.Parse(File.ReadAllText(path)).RootElement.GetProperty("highWaterUtc").GetDateTime());
        }
        finally
        {
            if (Directory.Exists(Path.GetDirectoryName(path))) Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void UnreadableStartupJournalMustReloadBeforePublishingOrReplacingExistingEpoch()
    {
        var path = Path.Join(Path.GetTempPath(), "jfh-native-" + Guid.NewGuid().ToString("N"), "completions.json");
        var sessions = new Mock<ISessionManager>();
        var user = CreateTestUser("native owner");
        _mockUserManager.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var item = new Movie { Id = Guid.NewGuid(), RunTimeTicks = 100 };
        try
        {
            using var original = NativeService(sessions, path);
            Stop(sessions, new PlaybackStopEventArgs { Item = item, Users = [user], PlayedToCompletion = true, PlaybackPositionTicks = 95 });
            var proof = NativeRow(original, user, item).ConfirmedCompletion!.Value;
            var persisted = File.ReadAllText(path);
            WatchHistoryService restarted;
            using (var unreadable = File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                restarted = NativeService(new Mock<ISessionManager>(), path);
                Assert.Null(restarted.CaptureCompletionBaseline(user.Id));
                Assert.Null(restarted.GetCompletionSourceEpoch());
            }

            using (restarted)
            {
                Assert.Equal(persisted, File.ReadAllText(path));
                Assert.Equal(proof.Epoch, restarted.CaptureCompletionBaseline(user.Id)!.Value.Epoch);
                Assert.Equal(proof, NativeRow(restarted, user, item).ConfirmedCompletion);
            }

            using var finalRestart = NativeService(new Mock<ISessionManager>(), path);
            Assert.Equal(proof, NativeRow(finalRestart, user, item).ConfirmedCompletion);
        }
        finally
        {
            if (Directory.Exists(Path.GetDirectoryName(path))) Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void TemporarilyMissingStartupDirectoryReloadsRestoredJournalBeforeFirstBaselineWrite()
    {
        var root = Path.Join(Path.GetTempPath(), "jfh-native-" + Guid.NewGuid().ToString("N"));
        var directory = Path.Join(root, "journal");
        var displaced = Path.Join(root, "displaced");
        var path = Path.Join(directory, "completions.json");
        Directory.CreateDirectory(directory);
        var user = CreateTestUser("native owner");
        _mockUserManager.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var item = new Movie { Id = Guid.NewGuid(), RunTimeTicks = 100 };
        var clock = new NativeCompletionClock { Now = DateTime.UtcNow.AddHours(-1) };
        try
        {
            var sessions = new Mock<ISessionManager>();
            (DateTime CompletedAtUtc, Guid Epoch, long Sequence) proof;
            using (var original = NativeService(sessions, path))
            {
                original.CompletionClock = clock;
                Stop(sessions, new PlaybackStopEventArgs { Item = item, Users = [user], PlayedToCompletion = true, PlaybackPositionTicks = 95 });
                proof = NativeRow(original, user, item).ConfirmedCompletion!.Value;
            }

            var persisted = File.ReadAllText(path);
            Directory.Move(directory, displaced);
            using var restarted = new WatchHistoryService(_mockLibraryManager.Object, _mockConfigService.Object, _mockUserManager.Object, _mockUserDataManager.Object,
                _mockPluginLog.Object, _mockLogger.Object, completionContext: (null, new Mock<ISessionManager>().Object, path)) { CompletionClock = clock };
            Directory.Move(displaced, directory);
            var baseline = restarted.CaptureCompletionBaseline(user.Id)!.Value;
            Assert.Equal(proof.Epoch, baseline.Epoch);
            Assert.Equal(proof.Sequence, baseline.Sequence);
            Assert.Equal(persisted, File.ReadAllText(path));
            Assert.Equal(proof, NativeRow(restarted, user, item).ConfirmedCompletion);
            using var finalRestart = NativeService(new Mock<ISessionManager>(), path);
            Assert.Equal(proof, NativeRow(finalRestart, user, item).ConfirmedCompletion);
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FreshCompletionEpochRequiresConfirmedMissingFileInAvailableDirectory(bool parentAvailable)
    {
        var root = Path.Join(Path.GetTempPath(), "jfh-native-" + Guid.NewGuid().ToString("N"));
        var directory = Path.Join(root, "journal");
        var path = Path.Join(directory, "completions.json");
        Directory.CreateDirectory(root);
        if (parentAvailable) Directory.CreateDirectory(directory);
        var user = CreateTestUser("native owner");
        _mockUserManager.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        try
        {
            using var service = new WatchHistoryService(_mockLibraryManager.Object, _mockConfigService.Object, _mockUserManager.Object, _mockUserDataManager.Object,
                _mockPluginLog.Object, _mockLogger.Object, completionContext: (null, new Mock<ISessionManager>().Object, path));
            if (!parentAvailable)
            {
                Assert.Null(service.GetCompletionSourceEpoch());
                Assert.Null(service.CaptureCompletionBaseline(user.Id));
                Assert.False(Directory.Exists(directory));
                Directory.CreateDirectory(directory);
            }

            var baseline = service.CaptureCompletionBaseline(user.Id)!.Value;
            Assert.NotEqual(Guid.Empty, baseline.Epoch);
            Assert.Equal(0, baseline.Sequence);
            using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            Assert.Equal(baseline.Epoch, json.RootElement.GetProperty("epoch").GetGuid());
            Assert.Empty(json.RootElement.GetProperty("entries").EnumerateArray());
        }
        finally
        {
            Directory.Delete(root, true);
        }
    }

    [Fact]
    public void PendingOriginalCapacityOverflowInvalidatesChronologyWithoutIncreasingJournalBound()
    {
        var path = Path.Join(Path.GetTempPath(), "jfh-native-" + Guid.NewGuid().ToString("N"), "completions.json");
        var sessions = new Mock<ISessionManager>();
        var user = CreateTestUser("native owner");
        _mockUserManager.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var clock = new NativeCompletionClock { Now = DateTime.UtcNow.AddHours(-1) };
        var items = Enumerable.Range(0, 3).Select(_ => new Movie { Id = Guid.NewGuid(), RunTimeTicks = 100 }).ToArray();
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            using var service = new WatchHistoryService(_mockLibraryManager.Object, _mockConfigService.Object, _mockUserManager.Object, _mockUserDataManager.Object,
                _mockPluginLog.Object, _mockLogger.Object, completionContext: (null, sessions.Object, path)) { CompletionCapacity = 2, CompletionClock = clock };
            var baseline = service.CaptureCompletionBaseline(user.Id)!.Value;
            foreach (var item in items)
            {
                sessions.Raise(manager => manager.PlaybackStart += null, new PlaybackProgressEventArgs { Item = item, Users = [user], PlaySessionId = item.Id.ToString("N") });
            }

            service.WriteCompletions = (_, _) => throw new IOException("offline");
            foreach (var item in items)
            {
                sessions.Raise(manager => manager.PlaybackStopped += null, new PlaybackStopEventArgs { Item = item, Users = [user], PlaySessionId = item.Id.ToString("N"), PlayedToCompletion = true, PlaybackPositionTicks = 95 });
            }

            Assert.Null(service.CaptureCompletionBaseline(user.Id));
            Assert.Null(service.GetCompletionSourceEpoch());
            service.WriteCompletions = (target, text) => Jellyfin.Plugin.JellyfinHelper.Services.Common.AtomicFile.WriteAllText(target, text);
            var recovered = service.CaptureCompletionBaseline(user.Id)!.Value;
            Assert.NotEqual(baseline.Epoch, recovered.Epoch);
            Assert.Equal(0, recovered.Sequence);
            Assert.Null(NativeRow(service, user, items[2]).ConfirmedCompletedAtUtc);
            Assert.Null(NativeRow(service, user, items[0]).ConfirmedCompletion);
            using var json = System.Text.Json.JsonDocument.Parse(File.ReadAllText(path));
            Assert.Equal(2, json.RootElement.GetProperty("entries").GetArrayLength());
        }
        finally
        {
            if (Directory.Exists(Path.GetDirectoryName(path))) Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void ProfileCopiesOnePublishedCompletionSnapshotRatherThanRetryingBetweenRows()
    {
        var path = Path.Join(Path.GetTempPath(), "jfh-native-" + Guid.NewGuid().ToString("N"), "completions.json");
        var sessions = new Mock<ISessionManager>();
        var user = CreateTestUser("native owner");
        _mockUserManager.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var items = Enumerable.Range(0, 2).Select(_ => new Movie { Id = Guid.NewGuid(), RunTimeTicks = 100 }).ToArray();
        try
        {
            using var service = NativeService(sessions, path);
            service.CaptureCompletionBaseline(user.Id);
            service.WriteCompletions = (_, _) => throw new IOException("offline");
            foreach (var item in items)
            {
                Stop(sessions, new PlaybackStopEventArgs { Item = item, Users = [user], PlayedToCompletion = true, PlaybackPositionTicks = 95 });
                _mockUserDataManager.Setup(manager => manager.GetUserData(user, item)).Returns(new UserItemData { Key = "played", Played = true, PlayCount = 1 });
            }

            var attempts = 0;
            service.WriteCompletions = (target, text) =>
            {
                if (++attempts == 1) throw new IOException("offline");
                Jellyfin.Plugin.JellyfinHelper.Services.Common.AtomicFile.WriteAllText(target, text);
            };
            var unavailable = service.BuildProfile(user, items, [], collectionIds: []);
            Assert.Equal(2, unavailable.WatchedItems.Count);
            Assert.All(unavailable.WatchedItems, row => Assert.Null(row.ConfirmedCompletion));
            Assert.Equal(1, attempts);
            var recovered = service.BuildProfile(user, items, [], collectionIds: []);
            Assert.All(recovered.WatchedItems, row => Assert.NotNull(row.ConfirmedCompletion));
            Assert.All(unavailable.WatchedItems, row => Assert.Null(row.ConfirmedCompletion));
        }
        finally
        {
            if (Directory.Exists(Path.GetDirectoryName(path))) Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void DelayedOriginalStopCannotReplaceNewerObservedCompletionForSameItem()
    {
        var path = Path.Join(Path.GetTempPath(), "jfh-native-" + Guid.NewGuid().ToString("N"), "completions.json");
        var sessions = new Mock<ISessionManager>();
        var user = CreateTestUser("native owner");
        var item = new Movie { Id = Guid.NewGuid(), RunTimeTicks = 100 };
        var observed = DateTime.UtcNow.AddHours(-1);
        var clock = new NativeCompletionClock { Now = observed };
        var newerStopDuringLookup = false;
        using var service = NativeService(sessions, path);
        service.CompletionClock = clock;
        _mockUserManager.Setup(manager => manager.GetUserById(user.Id)).Callback(() =>
        {
            if (!newerStopDuringLookup) return;
            newerStopDuringLookup = false;
            clock.Now = observed.AddSeconds(1);
            Stop(sessions, new PlaybackStopEventArgs { Item = item, Users = [user], PlayedToCompletion = true, PlaybackPositionTicks = 95 });
        }).Returns(user);
        try
        {
            service.CaptureCompletionBaseline(user.Id);
            var session = Guid.NewGuid().ToString("N");
            sessions.Raise(manager => manager.PlaybackStart += null, new PlaybackProgressEventArgs { Item = item, Users = [user], PlaySessionId = session });
            newerStopDuringLookup = true;
            sessions.Raise(manager => manager.PlaybackStopped += null, new PlaybackStopEventArgs { Item = item, Users = [user], PlaySessionId = session, PlayedToCompletion = true, PlaybackPositionTicks = 95 });
            var retained = NativeRow(service, user, item).ConfirmedCompletion!.Value;
            Assert.Equal(observed.AddSeconds(1), retained.CompletedAtUtc);
            Assert.Equal(1, retained.Sequence);
            Assert.Equal(2, service.CaptureCompletionBaseline(user.Id)!.Value.Sequence);
            using var restarted = NativeService(new Mock<ISessionManager>(), path);
            Assert.Equal(retained, NativeRow(restarted, user, item).ConfirmedCompletion);
        }
        finally
        {
            if (Directory.Exists(Path.GetDirectoryName(path))) Directory.Delete(Path.GetDirectoryName(path)!, true);
        }
    }

    [Fact]
    public void ConfirmedCompletionIsIndependentOfLatestPlaybackAndSurvivesDetachedCopiesAndExport()
    {
        var completed = DateTime.UtcNow.AddDays(-30);
        var row = new WatchedItemInfo { Played = true, PlayCount = 2, LastPlayedDate = DateTime.UtcNow.AddDays(-1),
            ConfirmedCompletedAtUtc = completed, PlaybackPositionTicks = 10, RuntimeTicks = 100 };
        var playback = row.CopyPlaybackHistory();
        var metadata = row.AtMetadataCutoff(DateTime.UtcNow);
        Assert.Equal(completed, playback.ConfirmedCompletedAtUtc);
        Assert.Equal(completed, metadata.ConfirmedCompletedAtUtc);
        var restored = System.Text.Json.JsonSerializer.Deserialize<WatchedItemInfo>(System.Text.Json.JsonSerializer.Serialize(row))!;
        Assert.Equal(completed, restored.ConfirmedCompletedAtUtc);
        playback.ConfirmedCompletedAtUtc = null;
        Assert.Equal(completed, row.ConfirmedCompletedAtUtc);
        var legacy = System.Text.Json.JsonSerializer.Deserialize<WatchedItemInfo>("{\"Played\":true,\"PlayCount\":2,\"LastPlayedDate\":\"2026-01-01T00:00:00Z\"}")!;
        Assert.Null(legacy.ConfirmedCompletedAtUtc);
        row.ConfirmedCompletedAtUtc = completed.ToLocalTime();
        Assert.Equal(completed, row.ConfirmedCompletedAtUtc);
        Assert.Equal(DateTimeKind.Utc, row.ConfirmedCompletedAtUtc!.Value.Kind);
    }

    [Fact]
    public void WatchedMoviesUseScopedProviderCreditsWithoutTreatingMetadataAcquisitionAsPlayback()
    {
        var user = CreateTestUser("provider credits");
        var movie = new Movie { Id = Guid.NewGuid(), ProviderIds = new() { ["Tmdb"] = "77" }, Path = "/media/scoped.mkv", Genres = ["Drama"] };
        var acquired = DateTime.UtcNow.AddHours(-1);
        var played = acquired.AddDays(-2);
        var metadata = new Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.TitleMetadataCache();
        metadata.Store(_mockConfigService.Object.GetConfiguration(), Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.TitleMetadataSnapshot.FromDetail(new Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery.SeerrMediaDetailResponse
        {
            Id = 77, Credits = new Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery.SeerrCredits
            {
                Cast = [], Crew = [new Jellyfin.Plugin.JellyfinHelper.Services.Seerr.Discovery.SeerrCrewMember { Id = 1, Name = "Writer", Job = "Writer" }]
            }
        }, "movie", acquired));
        using var service = new WatchHistoryService(_mockLibraryManager.Object, _mockConfigService.Object, _mockUserManager.Object, _mockUserDataManager.Object, _mockPluginLog.Object, _mockLogger.Object) { TitleMetadataCache = metadata };
        _mockLibraryManager.Setup(manager => manager.GetPeople(movie)).Throws(new IOException("native lookup unavailable"));
        _mockUserDataManager.Setup(manager => manager.GetUserData(user, movie)).Returns(new UserItemData { Key = "played", Played = true, LastPlayedDate = played });
        var row = Assert.Single(service.BuildProfile(user, [movie], [], collectionIds: []).WatchedItems);
        Assert.Equal("Writer", Assert.Single(row.WriterNames));
        Assert.Equal(acquired, row.Credits!.Crew!.AcquiredAtUtc);
        Assert.Equal(played, row.LastPlayedDate);
        Assert.Null(row.ConfirmedCompletedAtUtc);
        Assert.Null(row.AtMetadataCutoff(played).Credits!.Crew);
    }
    private static readonly string[] ParentSeriesGenres = ["Sci-Fi", "Drama"];
    private static readonly string[] OwnEpisodeGenres = ["Comedy"];

    private readonly Mock<ILibraryManager> _mockLibraryManager;
    private readonly Mock<IPluginConfigurationService> _mockConfigService;
    private readonly Mock<IUserManager> _mockUserManager;
    private readonly Mock<IUserDataManager> _mockUserDataManager;
    private readonly Mock<IPluginLogService> _mockPluginLog;
    private readonly Mock<ILogger<WatchHistoryService>> _mockLogger;
    private readonly WatchHistoryService _service;

    public WatchHistoryServiceTests()
    {
        _mockLibraryManager = new Mock<ILibraryManager>();
        _mockConfigService = new Mock<IPluginConfigurationService>();
        _mockConfigService.Setup(s => s.GetConfiguration()).Returns(new PluginConfiguration());
        _mockUserManager = new Mock<IUserManager>();
        _mockUserDataManager = new Mock<IUserDataManager>();
        _mockPluginLog = new Mock<IPluginLogService>();
        _mockLogger = new Mock<ILogger<WatchHistoryService>>();
        _service = new WatchHistoryService(
            _mockLibraryManager.Object,
            _mockConfigService.Object,
            _mockUserManager.Object,
            _mockUserDataManager.Object,
            _mockPluginLog.Object,
            _mockLogger.Object);
    }

    [Fact]
    public void GetUserWatchProfile_UserNotFound_ReturnsNull()
    {
        var userId = Guid.NewGuid();
        _mockUserManager.Setup(m => m.GetUserById(userId)).Returns((Jellyfin.Database.Implementations.Entities.User?)null);
        Assert.Null(_service.GetUserWatchProfile(userId));
    }

    [Fact]
    public void ASeriesFavoriteRetainsItsKnownWriterWithoutFabricatingPlayback()
    {
        var user = CreateTestUser("favorite credits");
        var series = new Series { Id = Guid.NewGuid(), Path = "/synthetic/favorite", Name = "Favorite", Genres = ["Drama"] };
        _mockUserDataManager.Setup(manager => manager.GetUserData(user, series)).Returns(new UserItemData { Key = "favorite", IsFavorite = true });
        _mockLibraryManager.Setup(manager => manager.GetPeople(series)).Returns([new PersonInfo { Name = "Writer A", Type = PersonKind.Writer }]);
        var profile = _service.BuildProfile(user, [], [series], collectionIds: []);
        var favorite = Assert.Single(profile.WatchedItems);
        Assert.Equal(new[] { "Writer A" }, favorite.WriterNames);
        Assert.NotNull(favorite.Credits!.Crew);
        Assert.True(favorite.IsFavorite);
        Assert.False(favorite.Played);
        Assert.Null(favorite.LastPlayedDate);
        Assert.Equal(0, favorite.PlayCount);
    }

    [Fact]
    public void AnUnplayedSeriesFavoriteCapturesDatedNumericMetadataWithoutInventingAnOutcomeTime()
    {
        var user = CreateTestUser("favorite numeric");
        var series = new Series
        {
            Id = Guid.NewGuid(), Path = "/media/favorite", Genres = ["Drama"], CommunityRating = 8,
            CriticRating = 20, ProductionYear = 2020, PremiereDate = DateTime.UtcNow.AddYears(-6), DateCreated = DateTime.UtcNow.AddDays(-4)
        };
        _mockUserDataManager.Setup(manager => manager.GetUserData(user, series)).Returns(new UserItemData { Key = "favorite", IsFavorite = true });
        var before = DateTime.UtcNow;
        var profile = _service.BuildProfile(user, [], [series], collectionIds: []);
        var after = DateTime.UtcNow;
        var favorite = Assert.Single(profile.WatchedItems);
        var captured = Assert.IsType<TitleScoringMetadataSnapshot>(favorite.ScoringMetadata);
        Assert.InRange(captured.AcquiredAtUtc, before, after);
        Assert.Equal(series.Id, captured.SourceItemId);
        Assert.True(captured.IsSeries);
        Assert.Equal(8, captured.CommunityRating);
        Assert.Equal(20, captured.CriticRating);
        Assert.Equal(2020, captured.Year);
        Assert.Equal(series.PremiereDate, captured.PremiereDate);
        Assert.Null(favorite.LastPlayedDate);
        Assert.False(favorite.HasPlaybackActivity());
        var original = Assert.Single(TrainingDataBuilder.BuildExamples([], [profile], TestContext.Current.CancellationToken).Examples);
        Assert.Equal(DateTime.UnixEpoch, original.GeneratedAtUtc);
        Assert.Equal(captured.AcquiredAtUtc, original.FeatureEvidenceAtUtc);
        Assert.True(original.Features.HasRatingMetadata);
        Assert.True(original.Features.HasYearMetadata);
        Assert.True(original.Features.HasRecencyMetadata);
        Assert.Equal(.53, original.Features.CombinedCriticScore, 12);
        Assert.Equal(captured.AcquiredAtUtc, original.Copy().FeatureEvidenceAtUtc);
        var features = new Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Scoring.CandidateFeatures { FeatureDerivationVersion = 3 };
        TrainingFeatureComputer.ApplyNumericMetadata(features, captured, after, 2020);
        Assert.True(features.HasRatingMetadata);
        Assert.True(features.HasYearMetadata);
        Assert.True(features.HasRecencyMetadata);
        Assert.Equal(.53, features.CombinedCriticScore, 12);
        Assert.Equal(1, features.YearProximityScore);
        Assert.Null(favorite.AtMetadataCutoff(before.AddTicks(-1)).ScoringMetadata);
    }

    [Theory]
    [InlineData(2, false)]
    [InlineData(9, false)]
    [InlineData(2, true)]
    [InlineData(9, true)]
    public void AnExplicitRatingWithoutPlaybackIsAnObservedOpinionNotACompletedWatch(double rating, bool series)
    {
        var user = CreateTestUser("rated only");
        BaseItem title = series ? new Series() : new Movie();
        title.Id = Guid.NewGuid();
        title.Path = "/media/rated";
        title.Genres = ["Drama"];
        title.Tags = ["courtroom", "justice"];
        title.RunTimeTicks = 1000;
        _mockUserDataManager.Setup(manager => manager.GetUserData(user, title)).Returns(new UserItemData { Key = "rating", Rating = rating });
        var profile = _service.BuildProfile(user, series ? [] : [title], series ? [title] : [], collectionIds: []);
        var row = Assert.Single(profile.WatchedItems);
        Assert.True(row.HasMeaningfulInteraction());
        Assert.False(row.HasPlaybackActivity());
        Assert.Equal(0, profile.WatchedMovieCount);
        Assert.Equal(0, profile.WatchedSeriesCount);
        Assert.Equal(0, ContentScoring.ComputeCompletionRatio(row));
        var example = Assert.Single(TrainingDataBuilder.BuildExamples([], [profile], TestContext.Current.CancellationToken).Examples);
        Assert.True(example.IsObserved);
        Assert.Equal(rating / 10, example.Label);
        Assert.Null(row.LastPlayedDate);
        Assert.Equal(rating > 5 ? 1 : 0, ContentFitProfile.Create(profile).ScoreTags(["courtroom", "justice"]), 12);
        Assert.Equal(rating > 5, PreferenceBuilder.BuildGenrePreferenceVector(profile).ContainsKey("Drama"));
    }

    [Fact]
    public void CachedProviderMetadataIsCapturedForMoviesAndParentSeriesWithoutModifyingLocalTags()
    {
        var cache = new TitleMetadataCache();
        var config = _mockConfigService.Object.GetConfiguration();
        var snapshot = new TitleMetadataSnapshot { TmdbId = 123, MediaType = "tv", Keywords = ["anime"], FetchedAtUtc = DateTime.UtcNow };
        cache.Store(config, snapshot);
        var published = cache.Get(config, 123, "tv")!;
        Assert.Equal(snapshot.TmdbId, published.TmdbId);
        Assert.Equal(snapshot.Keywords, published.Keywords);
        Assert.Equal(snapshot.FetchedAtUtc, published.FetchedAtUtc);
        Assert.Equal(snapshot.FetchedAtUtc, published.FieldFetchedAtUtc![nameof(TitleMetadataSnapshot.Keywords)]);
        Assert.Null(snapshot.FieldFetchedAtUtc);
        Assert.NotNull(published.ObservationScope);
        Assert.Null(snapshot.ObservationScope);
        var user = CreateTestUser("cached metadata");
        var parent = new Series { Id = Guid.NewGuid(), Name = "Parent", Genres = ["Animation"], ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "123" } };
        var episode = new Episode { Id = Guid.NewGuid(), SeriesId = parent.Id, Name = "Episode", Tags = ["own episode tag"] };
        _mockUserDataManager.Setup(manager => manager.GetUserData(user, episode)).Returns(new UserItemData { Key = "episode", Played = true, PlayCount = 1 });
        var service = new WatchHistoryService(_mockLibraryManager.Object, _mockConfigService.Object, _mockUserManager.Object, _mockUserDataManager.Object,
            _mockPluginLog.Object, _mockLogger.Object) { TitleMetadataCache = cache };
        var profile = service.BuildProfile(user, [episode], [parent], collectionIds: []);
        var row = Assert.Single(profile.WatchedItems);
        Assert.Same(published, row.TitleMetadata);
        Assert.Equal(["own episode tag"], row.OwnTags);
        Assert.DoesNotContain("anime", episode.Tags);
        Assert.Same(published, row.CopyPlaybackHistory().TitleMetadata);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void EpisodeYearsHaveTheSameParentOwnerInLiveAndAcceptedHistoricalProfiles(bool parentLinked, bool parentAvailable)
    {
        var user = CreateTestUser("year owner");
        var parent = new Series { Id = Guid.NewGuid(), Path = "/media/parent", ProductionYear = 2010 };
        var episode = new Episode { Id = Guid.NewGuid(), SeriesId = parentLinked ? parent.Id : Guid.Empty, Path = "/media/parent/episode.mkv", ProductionYear = 2026 };
        _mockUserDataManager.Setup(manager => manager.GetUserData(user, episode)).Returns(new UserItemData { Key = "episode", Played = true, LastPlayedDate = DateTime.UtcNow.AddDays(-1) });
        var profile = _service.BuildProfile(user, [episode], parentAvailable ? [parent] : [], collectionIds: []);
        var live = Assert.Single(profile.WatchedItems);
        var historical = live.AtMetadataCutoff(DateTime.UtcNow.AddMinutes(1));
        Assert.Equal(parentAvailable ? 2010 : (int?)null, live.Year);
        Assert.Equal(live.Year, historical.Year);
        var historicalProfile = new UserWatchProfile { WatchedItems = [historical] };
        Assert.Equal(ContentScoring.ComputeAverageYear(profile), ContentScoring.ComputeAverageYear(historicalProfile));
        Assert.Equal(2026, episode.ProductionYear);
        Assert.Equal(2010, parent.ProductionYear);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CachedProviderGenresFillMissingHistoryGenresWithoutChangingLibraryMetadata(bool local)
    {
        var cache = new TitleMetadataCache();
        cache.Store(_mockConfigService.Object.GetConfiguration(), new TitleMetadataSnapshot { TmdbId = 123, GenreIds = [16], Keywords = ["anime"], FetchedAtUtc = DateTime.UtcNow });
        var user = CreateTestUser("missing genres");
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Watched", Genres = local ? ["Drama"] : [], ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "123" } };
        _mockUserDataManager.Setup(manager => manager.GetUserData(user, movie)).Returns(new UserItemData { Key = "movie", Played = true, PlayCount = 1 });
        var service = new WatchHistoryService(_mockLibraryManager.Object, _mockConfigService.Object, _mockUserManager.Object, _mockUserDataManager.Object,
            _mockPluginLog.Object, _mockLogger.Object) { TitleMetadataCache = cache };
        var profile = service.BuildProfile(user, [movie], [], collectionIds: []);
        var row = Assert.Single(profile.WatchedItems);
        Assert.Equal(local ? new[] { "Drama" } : ["Animation"], row.Genres);
        Assert.Equal(local ? new[] { "Drama" } : [], row.LocalGenres);
        Assert.Equal(row.LocalGenres, row.CopyPlaybackHistory().LocalGenres);
        if (local) Assert.NotSame(row.LocalGenres, row.CopyPlaybackHistory().LocalGenres);
        Assert.Equal(1, profile.GenreDistribution[local ? "Drama" : "Animation"]);
        Assert.Equal(local ? new[] { "Drama" } : [], movie.Genres);
        Assert.Empty(movie.Tags);
    }

    [Fact]
    public void ArrSourceGenresFillAnOtherwiseEmptyHistoryWithoutSeerrOrInventedLocalTags()
    {
        var config = new PluginConfiguration { RadarrInstances = [new ArrInstanceConfig { Url = "https://radarr.example.test", ApiKey = "test" }] };
        _mockConfigService.Setup(value => value.GetConfiguration()).Returns(config);
        var cache = new TitleMetadataCache();
        cache.StoreSupplemental(config, new TitleMetadataSnapshot { TmdbId = 123, SourceGenres = ["Animation", "Children"], FetchedAtUtc = DateTime.UtcNow }, new("radarr", "https://radarr.example.test", "test"), null);
        var user = CreateTestUser("source genres");
        var movie = new Movie { Id = Guid.NewGuid(), ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "123" } };
        _mockUserDataManager.Setup(value => value.GetUserData(user, movie)).Returns(new UserItemData { Key = "movie", Played = true, PlayCount = 1 });
        var service = new WatchHistoryService(_mockLibraryManager.Object, _mockConfigService.Object, _mockUserManager.Object, _mockUserDataManager.Object, _mockPluginLog.Object, _mockLogger.Object) { TitleMetadataCache = cache };
        var row = Assert.Single(service.BuildProfile(user, [movie], [], collectionIds: []).WatchedItems);
        Assert.Contains("Animation", row.Genres);
        Assert.Contains("Kids", row.Genres);
        Assert.Empty(Assert.IsType<IReadOnlyList<string>>(row.LocalGenres, exactMatch: false));
        Assert.Empty(movie.Genres);
        Assert.Empty(movie.Tags);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void ASeriesFavoriteUsesTypedProviderMetadataAndFallbackGenresWithoutPlayback(bool missingLocalMetadata)
    {
        var cache = new TitleMetadataCache();
        cache.Store(_mockConfigService.Object.GetConfiguration(), new TitleMetadataSnapshot { TmdbId = 123, MediaType = "tv", GenreIds = [16], Keywords = ["anime"], FetchedAtUtc = DateTime.UtcNow });
        var user = CreateTestUser("favorite metadata");
        var series = new Series { Id = Guid.NewGuid(), Name = "Favorite series", ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "123" } };
        if (missingLocalMetadata)
        {
            series.Name = null!;
            series.Genres = null!;
            series.Studios = null!;
            series.Tags = null!;
        }

        var originalGenres = series.Genres;
        _mockUserDataManager.Setup(manager => manager.GetUserData(user, series)).Returns(new UserItemData { Key = "favorite", IsFavorite = true });
        var service = new WatchHistoryService(_mockLibraryManager.Object, _mockConfigService.Object, _mockUserManager.Object, _mockUserDataManager.Object,
            _mockPluginLog.Object, _mockLogger.Object) { TitleMetadataCache = cache };
        var profile = service.BuildProfile(user, [], [series], collectionIds: []);
        var row = Assert.Single(profile.WatchedItems);
        Assert.True(row.IsFavorite);
        Assert.False(row.Played);
        Assert.Equal("tv", row.TitleMetadata!.MediaType);
        Assert.Contains("Animation", row.Genres);
        Assert.Equal(1, profile.GenreDistribution["Animation"]);
        Assert.Empty(Assert.IsType<IReadOnlyList<string>>(row.LocalGenres, exactMatch: false));
        Assert.Equal(originalGenres, series.Genres);
        Assert.Equal(missingLocalMetadata ? string.Empty : "Favorite series", row.Name);
    }

    [Fact]
    public void OrphanEpisodeCannotUseAMovieSnapshotWithTheSameNumericProviderId()
    {
        var cache = new TitleMetadataCache();
        cache.Store(_mockConfigService.Object.GetConfiguration(), new TitleMetadataSnapshot { TmdbId = 123, GenreIds = [16], FetchedAtUtc = DateTime.UtcNow });
        var user = CreateTestUser("orphan metadata");
        var episode = new Episode { Id = Guid.NewGuid(), Name = "Orphan", ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "123" } };
        _mockUserDataManager.Setup(manager => manager.GetUserData(user, episode)).Returns(new UserItemData { Key = "orphan", Played = true });
        var service = new WatchHistoryService(_mockLibraryManager.Object, _mockConfigService.Object, _mockUserManager.Object, _mockUserDataManager.Object,
            _mockPluginLog.Object, _mockLogger.Object) { TitleMetadataCache = cache };
        var row = Assert.Single(service.BuildProfile(user, [episode], [], collectionIds: []).WatchedItems);
        Assert.Null(row.TitleMetadata);
        Assert.Empty(row.Genres);
    }

    [Fact]
    public void SessionActivityIsKeptSeparateFromWatchedOutcomes()
    {
        var user = CreateTestUser("active-without-watches");
        user.LastActivityDate = DateTime.UtcNow.AddHours(-1);
        var profile = _service.BuildProfile(user, [], [], collectionIds: []);
        Assert.Equal(user.LastActivityDate, profile.LastSessionActivityDate);
        Assert.Null(profile.LastActivityDate);
        Assert.Empty(profile.WatchedItems);
        Assert.Equal(0, profile.WatchedMovieCount);
    }

    [Theory]
    [InlineData(null)]
    [InlineData(6)]
    [InlineData(18)]
    public void GetUserParentalPolicy_ReadsCurrentPolicyWithoutBuildingHistory(int? maximum)
    {
        var user = CreateTestUser("policy");
        user.MaxParentalRatingScore = maximum;
        _mockUserManager.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        Assert.Equal((true, maximum), _service.GetUserParentalPolicy(user.Id));
        _mockLibraryManager.Verify(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>()), Times.Never);
    }

    [Fact]
    public void CurrentAccessReadsAuthoritativeUserQueriesWithoutRebuildingPlaybackHistory()
    {
        var user = CreateTestUser("current access");
        var episode = Guid.NewGuid();
        var series = Guid.NewGuid();
        _mockUserManager.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        _mockLibraryManager.Setup(manager => manager.GetItemIds(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => query.IsFolder == true ? [series] : [episode]);

        var allowed = Assert.IsType<IReadOnlySet<Guid>>(_service.GetCurrentAccessibleItemIds(user.Id), exactMatch: false);

        Assert.Equal(2, allowed.Count);
        Assert.Contains(episode, allowed);
        Assert.Contains(series, allowed);
        _mockLibraryManager.Verify(manager => manager.ConfigureUserAccess(It.Is<InternalItemsQuery>(query => query.User == user && !query.GroupByPresentationUniqueKey), user), Times.Exactly(2));
        _mockLibraryManager.Verify(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>()), Times.Never);
        _mockUserDataManager.Verify(manager => manager.GetUserData(It.IsAny<User>(), It.IsAny<BaseItem>()), Times.Never);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void MissingOrDisabledAccountsCannotAuthorizeEpisodeSamples(bool disabled)
    {
        var user = CreateTestUser("unavailable access");
        user.SetPermission(Jellyfin.Database.Implementations.Enums.PermissionKind.IsDisabled, true);
        _mockUserManager.Setup(manager => manager.GetUserById(user.Id)).Returns(disabled ? user : null);
        Assert.Null(_service.GetCurrentAccessibleItemIds(user.Id));
        _mockLibraryManager.Verify(manager => manager.GetItemIds(It.IsAny<InternalItemsQuery>()), Times.Never);
    }

    [Fact]
    public void InterfaceDefaultAccessKeepsAnUnavailableScopeUnknown()
    {
        IWatchHistoryService unavailable = new LegacyHistoryProvider(new UserWatchProfile());
        Assert.Null(unavailable.GetCurrentAccessibleItemIds(Guid.NewGuid()));
        var allowed = new HashSet<Guid> { Guid.NewGuid() };
        IWatchHistoryService observed = new LegacyHistoryProvider(new UserWatchProfile { AccessibleItemIds = allowed });
        Assert.Same(allowed, observed.GetCurrentAccessibleItemIds(Guid.NewGuid()));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GetUserParentalPolicy_UnavailableAccountsHaveNoPolicy(bool disabled)
    {
        var user = CreateTestUser("unavailable");
        user.SetPermission(Jellyfin.Database.Implementations.Enums.PermissionKind.IsDisabled, true);
        _mockUserManager.Setup(manager => manager.GetUserById(user.Id)).Returns(disabled ? user : null);
        Assert.Equal((false, (int?)null), _service.GetUserParentalPolicy(user.Id));
        _mockLibraryManager.Verify(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>()), Times.Never);
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(true, 6)]
    public void InterfaceDefaultPolicy_UsesTheLegacyProfileProvider(bool available, int? maximum)
    {
        IWatchHistoryService legacy = new LegacyHistoryProvider(available ? new UserWatchProfile { MaxParentalRating = maximum } : null);
        Assert.Equal((available, available ? maximum : null), legacy.GetUserParentalPolicy(Guid.NewGuid()));
        Assert.Null(legacy.GetCurrentMediaTarget(Guid.NewGuid()));
    }

    private sealed class LegacyHistoryProvider(UserWatchProfile? profile) : IWatchHistoryService
    {
        public UserWatchProfile? GetUserWatchProfile(Guid userId) => profile;

        public Collection<UserWatchProfile> GetAllUserWatchProfiles() => [];

        public IReadOnlyCollection<Guid> GetAllUserIds() => [];

        public IReadOnlyDictionary<Guid, int> GetSeriesEpisodeCounts() => new Dictionary<Guid, int>();
    }

    [Fact]
    public void GetAllUserWatchProfiles_NoUsers_ReturnsEmptyCollection()
    {
        _mockUserManager.Setup(m => m.GetUsers()).Returns(Enumerable.Empty<Jellyfin.Database.Implementations.Entities.User>());
        _mockLibraryManager.Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(new List<BaseItem>());
        var result = _service.GetAllUserWatchProfiles();
        Assert.NotNull(result);
        Assert.Empty(result);
    }

    [Fact]
    public void GetAllUserWatchProfiles_ExceptionInBuildProfile_SkipsUserAndContinues()
    {
        var user1 = CreateTestUser("alice");
        var user2 = CreateTestUser("bob-throws");
        var user3 = CreateTestUser("charlie");
        _mockUserManager.Setup(m => m.GetUsers()).Returns(new[] { user1, user2, user3 }.AsQueryable());
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Test Movie" };
        _mockLibraryManager.Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(new List<BaseItem> { movie });
        _mockUserDataManager
            .Setup(m => m.GetUserData(It.Is<Jellyfin.Database.Implementations.Entities.User>(u => u.Username == "bob-throws"), It.IsAny<BaseItem>()))
            .Throws(new InvalidOperationException("Simulated failure for bob-throws"));
        _mockUserDataManager
            .Setup(m => m.GetUserData(It.Is<Jellyfin.Database.Implementations.Entities.User>(u => u.Username != "bob-throws"), It.IsAny<BaseItem>()))
            .Returns((UserItemData?)null);
        var result = _service.GetAllUserWatchProfiles();
        Assert.Equal(2, result.Count);
        Assert.Contains(result, p => p.UserName == "alice");
        Assert.Contains(result, p => p.UserName == "charlie");
        Assert.DoesNotContain(result, p => p.UserName == "bob-throws");
    }

    [Fact]
    public void PlayedRatedSeriesContainersDoNotDuplicateMovieOrEpisodePlaybackRuntime()
    {
        var user = CreateTestUser("runtime");
        _mockUserManager.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var series = new Series { Id = Guid.NewGuid(), Path = "/media/show", RunTimeTicks = TimeSpan.FromMinutes(45).Ticks };
        var episode = new Episode { Id = Guid.NewGuid(), SeriesId = series.Id, Path = "/media/show/1.mkv", RunTimeTicks = TimeSpan.FromMinutes(45).Ticks };
        var movie = new Movie { Id = Guid.NewGuid(), Path = "/media/movie.mkv", RunTimeTicks = TimeSpan.FromMinutes(90).Ticks };
        _mockLibraryManager.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => query.IncludeItemTypes.Contains(BaseItemKind.Series) ? [series] : [episode, movie]);
        _mockUserDataManager.Setup(manager => manager.GetUserData(user, It.IsAny<BaseItem>())).Returns((Jellyfin.Database.Implementations.Entities.User _, BaseItem item) => new UserItemData { Key = item.Id.ToString(), Played = true, Rating = item.Id == series.Id ? 8 : 0 });
        var profile = _service.GetUserWatchProfile(user.Id)!;
        Assert.Equal(TimeSpan.FromMinutes(135).Ticks, profile.TotalWatchTimeTicks);
        Assert.Equal(1, profile.WatchedEpisodeCount);
        Assert.Equal(1, profile.WatchedMovieCount);
    }

    [Theory]
    [InlineData("playback")]
    [InlineData("access")]
    [InlineData("library")]
    [InlineData("config")]
    public void CurrentMediaAggregateIsReadWithoutProfileQueriesAndInvalidatedByCurrentEvidenceChanges(string change)
    {
        var user = CreateTestUser("aggregate");
        _mockUserManager.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var series = new Series { Id = Guid.NewGuid(), Path = "/media/show" };
        var episode = new Episode { Id = Guid.NewGuid(), SeriesId = series.Id, Path = "/media/show/1.mkv", RunTimeTicks = TimeSpan.FromMinutes(45).Ticks };
        var movie = new Movie { Id = Guid.NewGuid(), Path = "/media/movie.mkv", RunTimeTicks = TimeSpan.FromMinutes(90).Ticks };
        _mockLibraryManager.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => query.IncludeItemTypes.Contains(BaseItemKind.Series) ? [series] : [episode, movie]);
        _mockUserDataManager.Setup(manager => manager.GetUserData(user, It.IsAny<BaseItem>())).Returns(new UserItemData { Key = "played", Played = true, LastPlayedDate = DateTime.UtcNow.AddDays(-1) });
        var referenceStart = DateTime.UtcNow;
        var profile = _service.GetUserWatchProfile(user.Id)!;
        var referenceEnd = DateTime.UtcNow;
        var expectedStart = Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.MediaTypeBalance.TargetSeriesShare(profile, referenceStart);
        var expectedEnd = Jellyfin.Plugin.JellyfinHelper.Services.Recommendation.Engine.MediaTypeBalance.TargetSeriesShare(profile, referenceEnd);
        var start = Assert.IsType<double>(expectedStart);
        var end = Assert.IsType<double>(expectedEnd);
        _mockLibraryManager.Invocations.Clear();
        _mockUserDataManager.Invocations.Clear();
        Assert.InRange(Assert.IsType<double>(_service.GetCurrentMediaTarget(user.Id)), Math.Min(start, end), Math.Max(start, end));
        _mockLibraryManager.VerifyNoOtherCalls();
        _mockUserDataManager.VerifyNoOtherCalls();
        switch (change)
        {
            case "playback":
                _mockUserDataManager.Raise(manager => manager.UserDataSaved += null, new UserDataSaveEventArgs { UserId = user.Id, Item = episode });
                break;
            case "access":
                _mockUserManager.Raise(manager => manager.OnUserUpdated += null, new Jellyfin.Data.Events.GenericEventArgs<Jellyfin.Database.Implementations.Entities.User>(user));
                break;
            case "library":
                _mockLibraryManager.Raise(manager => manager.ItemUpdated += null, _mockLibraryManager.Object, new ItemChangeEventArgs { Item = movie });
                break;
            case "config":
                _mockConfigService.Object.GetConfiguration().ExcludedLibraries = "changed library";
                break;
        }

        Assert.Null(_service.GetCurrentMediaTarget(user.Id));
        _mockLibraryManager.VerifyNoOtherCalls();
        _mockUserDataManager.VerifyNoOtherCalls();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LibraryDataLoadedBeforeAnInvalidationCannotBePublishedUnderTheNewAggregateEpoch(bool configChange)
    {
        var user = CreateTestUser("batch aggregate");
        _mockUserManager.Setup(manager => manager.GetUsers()).Returns([user]);
        _mockUserManager.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var movie = new Movie { Id = Guid.NewGuid(), Path = "/media/movie.mkv", RunTimeTicks = TimeSpan.FromMinutes(90).Ticks };
        _mockUserDataManager.Setup(manager => manager.GetUserData(user, movie)).Returns(new UserItemData { Key = "played", Played = true, LastPlayedDate = DateTime.UtcNow.AddDays(-1) });
        var changed = false;
        _mockLibraryManager.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) =>
        {
            if (!changed)
            {
                changed = true;
                if (configChange) _mockConfigService.Object.GetConfiguration().ExcludedLibraries = "new exclusion";
                else _mockLibraryManager.Raise(manager => manager.ItemRemoved += null, _mockLibraryManager.Object, new ItemChangeEventArgs { Item = movie });
            }

            return query.IncludeItemTypes.Contains(BaseItemKind.Series) ? [] : [movie];
        });
        Assert.NotEmpty(Assert.Single(_service.GetAllUserWatchProfiles()).WatchedItems);
        Assert.Null(_service.GetCurrentMediaTarget(user.Id));
        _mockConfigService.Object.GetConfiguration().ExcludedLibraries = "";
        Assert.NotNull(_service.GetUserWatchProfile(user.Id));
        Assert.NotNull(_service.GetCurrentMediaTarget(user.Id));
        _service.Dispose();
        Assert.Null(_service.GetCurrentMediaTarget(user.Id));
        _mockUserDataManager.VerifyRemove(manager => manager.UserDataSaved -= It.IsAny<EventHandler<UserDataSaveEventArgs>>(), Times.Once);
        _mockLibraryManager.VerifyRemove(manager => manager.ItemAdded -= It.IsAny<EventHandler<ItemChangeEventArgs>>(), Times.Once);
        _mockLibraryManager.VerifyRemove(manager => manager.ItemUpdated -= It.IsAny<EventHandler<ItemChangeEventArgs>>(), Times.Once);
        _mockLibraryManager.VerifyRemove(manager => manager.ItemRemoved -= It.IsAny<EventHandler<ItemChangeEventArgs>>(), Times.Once);
        _mockUserManager.VerifyRemove(manager => manager.OnUserUpdated -= It.IsAny<EventHandler<Jellyfin.Data.Events.GenericEventArgs<Jellyfin.Database.Implementations.Entities.User>>>(), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void AccessInvalidatedDuringAccountLookupCannotCertifyANewMediaAggregate(bool batch)
    {
        var user = CreateTestUser("account snapshot");
        var movie = new Movie { Id = Guid.NewGuid(), Path = "/media/movie.mkv" };
        _mockLibraryManager.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => query.IncludeItemTypes.Contains(BaseItemKind.Series) ? [] : [movie]);
        _mockUserDataManager.Setup(manager => manager.GetUserData(user, movie)).Returns(new UserItemData { Key = "played", Played = true });
        var invalidated = false;
        void Invalidate()
        {
            if (invalidated) return;
            invalidated = true;
            _mockUserManager.Raise(manager => manager.OnUserUpdated += null, new Jellyfin.Data.Events.GenericEventArgs<Jellyfin.Database.Implementations.Entities.User>(user));
        }
        _mockUserManager.Setup(manager => manager.GetUsers()).Returns(() => { Invalidate(); return [user]; });
        _mockUserManager.Setup(manager => manager.GetUserById(user.Id)).Returns(() => { Invalidate(); return user; });
        if (batch) Assert.NotEmpty(Assert.Single(_service.GetAllUserWatchProfiles()).WatchedItems);
        else Assert.NotEmpty(_service.GetUserWatchProfile(user.Id)!.WatchedItems);
        Assert.True(invalidated);
        Assert.Null(_service.GetCurrentMediaTarget(user.Id));
    }

    [Theory]
    [InlineData("deleted")]
    [InlineData("disabled")]
    [InlineData("rating")]
    [InlineData("playlist")]
    public void ACurrentPolicyMismatchWithholdsTheAggregateButPlaylistMetadataDoesNotInvalidatePlaybackEvidence(string change)
    {
        var user = CreateTestUser("aggregate policy");
        var movie = new Movie { Id = Guid.NewGuid(), Path = "/media/movie.mkv" };
        _mockUserManager.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        _mockLibraryManager.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => query.IncludeItemTypes.Contains(BaseItemKind.Series) ? [] : [movie]);
        _mockUserDataManager.Setup(manager => manager.GetUserData(user, movie)).Returns(new UserItemData { Key = "played", Played = true });
        _service.GetUserWatchProfile(user.Id);
        var before = _service.GetCurrentMediaTarget(user.Id);
        Assert.NotNull(before);
        _mockLibraryManager.Invocations.Clear();
        _mockUserDataManager.Invocations.Clear();
        if (change == "deleted") _mockUserManager.Setup(manager => manager.GetUserById(user.Id)).Returns((User?)null);
        if (change == "disabled") user.SetPermission(Jellyfin.Database.Implementations.Enums.PermissionKind.IsDisabled, true);
        if (change == "rating") user.MaxParentalRatingScore = 6;
        if (change == "playlist") _mockLibraryManager.Raise(manager => manager.ItemUpdated += null, _mockLibraryManager.Object, new ItemChangeEventArgs { Item = new MediaBrowser.Controller.Playlists.Playlist() });
        Assert.Equal(change == "playlist" ? before : null, _service.GetCurrentMediaTarget(user.Id));
        _mockLibraryManager.VerifyNoOtherCalls();
        _mockUserDataManager.VerifyNoOtherCalls();
    }

    [Fact]
    public void GetAllUserIds_ReturnsEveryLiveUser_EvenWhenProfileBuildWouldFail()
    {
        // GetAllUserIds must reflect the live user roster directly, not the profiles, so a user whose profile
        // build would throw (and is skipped by GetAllUserWatchProfiles) is still reported. Reconciliation
        // relies on this: a skipped user must never look removed and have their model files pruned.
        var alice = CreateTestUser("alice");
        var bobThrows = CreateTestUser("bob-throws");
        var charlie = CreateTestUser("charlie");
        _mockUserManager.Setup(m => m.GetUsers()).Returns(new[] { alice, bobThrows, charlie }.AsQueryable());

        var ids = _service.GetAllUserIds();

        Assert.Equal(3, ids.Count);
        Assert.Contains(alice.Id, ids);
        Assert.Contains(bobThrows.Id, ids);
        Assert.Contains(charlie.Id, ids);
    }

    [Fact]
    public void RatingOnlyHistoryRemainsExplicitFeedbackWithoutChangingTheWatchedCommunityAverage()
    {
        var user = CreateTestUser("rating evidence");
        var watched = new Movie { Id = Guid.NewGuid(), Path = "/media/watched.mkv", CommunityRating = 8 };
        var rated = new Movie { Id = Guid.NewGuid(), Path = "/media/rated.mkv", CommunityRating = 4 };
        _mockUserDataManager.Setup(manager => manager.GetUserData(user, watched)).Returns(new UserItemData { Key = "played", Played = true });
        _mockUserDataManager.Setup(manager => manager.GetUserData(user, rated)).Returns(new UserItemData { Key = "rated", Rating = 2 });
        var profile = _service.BuildProfile(user, [watched, rated], [], collectionIds: []);
        Assert.Equal(8, profile.AverageCommunityRating);
        Assert.Equal(2, Assert.Single(profile.WatchedItems, row => row.ItemId == rated.Id).UserRating);
        Assert.False(Assert.Single(profile.WatchedItems, row => row.ItemId == rated.Id).HasPlaybackActivity());
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RealLoadersKeepTheLastSeriesMetadataWithoutDuplicatingWatchStatistics(bool latestVirtual)
    {
        var user = CreateTestUser("last metadata");
        _mockUserManager.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        _mockUserManager.Setup(manager => manager.GetUsers()).Returns([user]);
        var series = Guid.NewGuid();
        var first = new Series { Id = series, Path = "/media/show", Genres = ["Drama"], Tags = ["old"], OfficialRating = "FSK 6" };
        var latest = new Series { Id = series, Path = "/media/show", Genres = ["Action"], Tags = ["new"], OfficialRating = "FSK 16", IsVirtualItem = latestVirtual };
        _mockLibraryManager.Setup(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns((InternalItemsQuery query) => query.IncludeItemTypes.Contains(BaseItemKind.Series) ? [first, latest] : []);
        _mockUserDataManager.Setup(manager => manager.GetUserData(user, It.IsAny<BaseItem>())).Returns(new UserItemData { Key = "favorite", IsFavorite = true });
        var single = _service.GetUserWatchProfile(user.Id)!;
        var batch = Assert.Single(_service.GetAllUserWatchProfiles());
        foreach (var profile in new[] { single, batch })
        {
            if (latestVirtual)
            {
                Assert.Empty(profile.WatchedItems);
                Assert.Empty(profile.FavoriteSeriesIds);
            }
            else
            {
                var favorite = Assert.Single(profile.WatchedItems);
                Assert.Equal(new[] { "new" }, favorite.Tags);
                Assert.Equal(new[] { "Action" }, favorite.Genres);
                Assert.Equal("FSK 16", favorite.OfficialRating);
                Assert.Equal(1, profile.FavoriteCount);
            }
        }
    }

    [Fact]
    public void GetAllUserIds_NoUsers_ReturnsEmpty()
    {
        _mockUserManager.Setup(m => m.GetUsers()).Returns(Enumerable.Empty<Jellyfin.Database.Implementations.Entities.User>());
        Assert.Empty(_service.GetAllUserIds());
    }

    [Fact]
    public void GetAllUserWatchProfiles_ResolvesAmbiguousCollectionMembershipOnceForTheBatch()
    {
        var first = CreateTestUser("first");
        var second = CreateTestUser("second");
        _mockUserManager.Setup(manager => manager.GetUsers()).Returns(new[] { first, second });
        var movie = new Movie { Id = Guid.NewGuid(), ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "123", ["TmdbCollection"] = "123" } };
        var collection = new BoxSet { Id = Guid.NewGuid(), ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "123" } };
        _mockLibraryManager.SetupSequence(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([movie]).Returns([]).Returns([collection]);
        _mockUserDataManager.Setup(manager => manager.GetUserData(It.IsAny<Jellyfin.Database.Implementations.Entities.User>(), movie)).Returns(new UserItemData { Key = "played", Played = true });
        var linked = new Mock<ILinkedChildrenService>();
        linked.Setup(service => service.GetLinkedChildrenIds(collection.Id, (int)MediaBrowser.Controller.Entities.LinkedChildType.Manual)).Returns([movie.Id]);
        var service = new WatchHistoryService(_mockLibraryManager.Object, _mockConfigService.Object, _mockUserManager.Object, _mockUserDataManager.Object, _mockPluginLog.Object, _mockLogger.Object, linked.Object);
        var profiles = service.GetAllUserWatchProfiles();
        Assert.Equal(2, profiles.Count);
        Assert.All(profiles, profile => Assert.Equal(123, Assert.Single(profile.WatchedItems).TmdbCollectionId));
        linked.Verify(provider => provider.GetLinkedChildrenIds(collection.Id, (int)MediaBrowser.Controller.Entities.LinkedChildType.Manual), Times.Once);
        _mockLibraryManager.Verify(manager => manager.GetItemList(It.Is<InternalItemsQuery>(query => query.IncludeItemTypes.Contains(BaseItemKind.BoxSet))), Times.Once);
    }

    [Fact]
    public void GetAllUserWatchProfiles_ReturnsProfilesForAllValidUsers()
    {
        var user1 = CreateTestUser("alice");
        var user2 = CreateTestUser("bob");
        _mockUserManager.Setup(m => m.GetUsers()).Returns(new[] { user1, user2 }.AsQueryable());
        _mockLibraryManager.Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(new List<BaseItem>());
        _mockUserDataManager.Setup(m => m.GetUserData(It.IsAny<Jellyfin.Database.Implementations.Entities.User>(), It.IsAny<BaseItem>())).Returns((UserItemData?)null);
        var result = _service.GetAllUserWatchProfiles();
        Assert.Equal(2, result.Count);
        Assert.Contains(result, p => p.UserName == "alice");
        Assert.Contains(result, p => p.UserName == "bob");
    }

    [Fact]
    public void LoadAllVideoItems_DelegatesWithVideoMediaType()
    {
        InternalItemsQuery? capturedQuery = null;
        _mockLibraryManager
            .Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Callback<InternalItemsQuery>(q => capturedQuery = q)
            .Returns(new List<BaseItem>());
        _service.LoadAllVideoItems();
        Assert.NotNull(capturedQuery);
        Assert.Contains(MediaType.Video, capturedQuery!.MediaTypes);
        Assert.Equal(false, capturedQuery.IsFolder);
    }

    [Fact]
    public void BuildProfile_MoviePlayed_IncrementsMovieCount()
    {
        var user = CreateTestUser("alice");
        _mockUserManager.Setup(m => m.GetUserById(user.Id)).Returns(user);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Test Movie",
            Genres = new[] { "Action", "Thriller" },
            CommunityRating = 7.5f,
            ProductionYear = 2023,
            RunTimeTicks = TimeSpan.FromMinutes(120).Ticks
        };
        _mockLibraryManager.Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(new List<BaseItem> { movie });
        _mockUserDataManager
            .Setup(m => m.GetUserData(user, movie))
            .Returns(new UserItemData { Key = "movie-key", Played = true, PlayCount = 1, LastPlayedDate = DateTime.UtcNow });
        var profile = _service.GetUserWatchProfile(user.Id);
        Assert.NotNull(profile);
        Assert.Equal(1, profile!.WatchedMovieCount);
        Assert.Equal(0, profile.WatchedEpisodeCount);
        Assert.Equal(0, profile.WatchedSeriesCount);
        var watchedItem = Assert.Single(profile.WatchedItems);
        Assert.Equal("Test Movie", watchedItem.Name);
        Assert.True(profile.TotalWatchTimeTicks > 0);
    }

    [Fact]
    public void BuildProfile_EpisodesFromSameSeries_CountsSeriesOnce()
    {
        var user = CreateTestUser("bob");
        _mockUserManager.Setup(m => m.GetUserById(user.Id)).Returns(user);
        var seriesId = Guid.NewGuid();
        var ep1 = new Episode { Id = Guid.NewGuid(), Name = "Episode 1", SeriesId = seriesId, Genres = new[] { "Drama" }, RunTimeTicks = TimeSpan.FromMinutes(45).Ticks };
        var ep2 = new Episode { Id = Guid.NewGuid(), Name = "Episode 2", SeriesId = seriesId, Genres = new[] { "Drama" }, RunTimeTicks = TimeSpan.FromMinutes(45).Ticks };
        _mockLibraryManager.Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(new List<BaseItem> { ep1, ep2 });
        _mockUserDataManager
            .Setup(m => m.GetUserData(user, It.IsAny<BaseItem>()))
            .Returns(new UserItemData { Key = "episode-key", Played = true, PlayCount = 1, LastPlayedDate = DateTime.UtcNow });
        var profile = _service.GetUserWatchProfile(user.Id);
        Assert.NotNull(profile);
        Assert.Equal(2, profile!.WatchedEpisodeCount);
        Assert.Equal(1, profile.WatchedSeriesCount);
        Assert.Equal(0, profile.WatchedMovieCount);
    }

    [Fact]
    public void BuildProfile_RepeatedSeriesIdentity_RetainsLastMetadataSnapshot()
    {
        var user = CreateTestUser("duplicates");
        var id = Guid.NewGuid();
        var episode = new Episode { Id = Guid.NewGuid(), SeriesId = id };
        var first = new Series { Id = id, Studios = ["Old Studio"], Tags = ["old tag"], OfficialRating = "FSK-0", Status = MediaBrowser.Model.Entities.SeriesStatus.Continuing };
        var last = new Series { Id = id, Studios = ["Current Studio"], Tags = ["current tag"], OfficialRating = "FSK-12", Status = MediaBrowser.Model.Entities.SeriesStatus.Ended };
        _mockUserDataManager.Setup(manager => manager.GetUserData(user, It.IsAny<BaseItem>())).Returns(new UserItemData { Key = "played", Played = true });
        var profile = _service.BuildProfile(user, [episode], [first, last]);
        var watched = Assert.Single(profile.WatchedItems);
        Assert.Equal(["Current Studio"], watched.SeriesStudios);
        Assert.Equal(["current tag"], watched.SeriesTags);
        Assert.Equal("Ended", watched.SeriesStatus);
        Assert.Equal("FSK-12", watched.OfficialRating);
    }

    [Fact]
    public void BuildProfile_EpisodeWithoutGenres_InheritsParentSeriesGenres()
    {
        // Episodes usually carry no genres of their own; the watched item must inherit the parent
        // series' genres so episode-based genre signals are not empty. Exercises the inheritance branch.
        var user = CreateTestUser("erin");
        _mockUserManager.Setup(m => m.GetUserById(user.Id)).Returns(user);
        var seriesId = Guid.NewGuid();
        var episode = new Episode { Id = Guid.NewGuid(), Name = "Genreless Episode", SeriesId = seriesId, Genres = System.Array.Empty<string>(), Studios = ["Episode Studio"], Tags = ["episode tag"], OfficialRating = "FSK-0", RunTimeTicks = TimeSpan.FromMinutes(45).Ticks };
        var endDate = DateTime.UtcNow.AddDays(-30);
        var series = new Series { Id = seriesId, Name = "Parent Show", Genres = ParentSeriesGenres, Studios = ["Parent Studio"], Tags = ["series tag"], OfficialRating = "FSK-16", Status = MediaBrowser.Model.Entities.SeriesStatus.Ended, EndDate = endDate };
        _mockLibraryManager
            .SetupSequence(m => m.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { episode })
            .Returns(new List<BaseItem> { series });
        _mockUserDataManager
            .Setup(m => m.GetUserData(user, It.IsAny<BaseItem>()))
            .Returns(new UserItemData { Key = "ep-key", Played = true, PlayCount = 1, LastPlayedDate = DateTime.UtcNow });

        var profile = _service.GetUserWatchProfile(user.Id);

        Assert.NotNull(profile);
        var watched = Assert.Single(profile!.WatchedItems, w => w.ItemId == episode.Id);
        Assert.Equal(ParentSeriesGenres, watched.Genres);
        Assert.Equal(["Episode Studio", "Parent Studio"], watched.Studios);
        Assert.Equal(["episode tag", "series tag"], watched.Tags);
        Assert.Equal(["episode tag"], watched.OwnTags);
        Assert.Equal(["Episode Studio"], watched.OwnStudios);
        Assert.Equal(["series tag"], watched.SeriesTags);
        Assert.Equal(["Parent Studio"], watched.SeriesStudios);
        Assert.Equal("Ended", watched.SeriesStatus);
        Assert.Equal(endDate, watched.EndDate);
        Assert.Equal("FSK-16", watched.OfficialRating);
        var examples = TrainingDataBuilder.BuildExamples([], new Collection<UserWatchProfile> { profile }, TestContext.Current.CancellationToken).Examples;
        Assert.Equal(.5, Assert.Single(examples).Features.SeriesCompletability);
        Assert.True(watched.ScoringMetadata!.AcquiredAtUtc > watched.LastPlayedDate);
        Assert.Null(watched.AtMetadataCutoff(watched.LastPlayedDate!.Value).SeriesStatus);
        watched.LastPlayedDate = watched.ScoringMetadata.AcquiredAtUtc.AddTicks(1);
        Assert.Equal(1, Assert.Single(TrainingDataBuilder.BuildExamples([], [profile], TestContext.Current.CancellationToken).Examples).Features.SeriesCompletability);
    }

    [Fact]
    public void BuildProfile_EpisodeWithOwnGenres_DoesNotInheritSeriesGenres()
    {
        // The inheritance branch is guarded by genres.Count == 0: an episode that has its own genres
        // must keep them and ignore the parent series' genres.
        var user = CreateTestUser("frank");
        _mockUserManager.Setup(m => m.GetUserById(user.Id)).Returns(user);
        var seriesId = Guid.NewGuid();
        var episode = new Episode { Id = Guid.NewGuid(), Name = "Own Genre Episode", SeriesId = seriesId, Genres = OwnEpisodeGenres, RunTimeTicks = TimeSpan.FromMinutes(45).Ticks };
        var series = new Series { Id = seriesId, Name = "Parent Show", Genres = ParentSeriesGenres };
        _mockLibraryManager
            .SetupSequence(m => m.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { episode })
            .Returns(new List<BaseItem> { series });
        _mockUserDataManager
            .Setup(m => m.GetUserData(user, It.IsAny<BaseItem>()))
            .Returns(new UserItemData { Key = "ep-key", Played = true, PlayCount = 1, LastPlayedDate = DateTime.UtcNow });

        var profile = _service.GetUserWatchProfile(user.Id);

        Assert.NotNull(profile);
        var watched = Assert.Single(profile!.WatchedItems, w => w.ItemId == episode.Id);
        Assert.Equal(OwnEpisodeGenres, watched.Genres);
    }

    [Fact]
    public void BuildProfile_WatchedEpisode_ResolvesParentSeriesTmdbId()
    {
        // A watched episode must carry its parent series' TMDb id (episodes rarely have a useful id of
        // their own), so recommendations can exclude a duplicate series entry of a partially watched show.
        var user = CreateTestUser("grace");
        _mockUserManager.Setup(m => m.GetUserById(user.Id)).Returns(user);
        var seriesId = Guid.NewGuid();
        var episode = new Episode { Id = Guid.NewGuid(), Name = "S01E01", SeriesId = seriesId, Genres = OwnEpisodeGenres, RunTimeTicks = TimeSpan.FromMinutes(45).Ticks };
        var series = new Series { Id = seriesId, Name = "Parent Show", Genres = ParentSeriesGenres };
        series.ProviderIds["Tmdb"] = "1399";
        _mockLibraryManager
            .SetupSequence(m => m.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { episode })
            .Returns(new List<BaseItem> { series });
        _mockUserDataManager
            .Setup(m => m.GetUserData(user, It.IsAny<BaseItem>()))
            .Returns(new UserItemData { Key = "ep-key", Played = true, PlayCount = 1, LastPlayedDate = DateTime.UtcNow });

        var profile = _service.GetUserWatchProfile(user.Id);

        Assert.NotNull(profile);
        var watched = Assert.Single(profile!.WatchedItems, w => w.ItemId == episode.Id);
        Assert.Equal(1399, watched.SeriesTmdbId);
    }

    [Fact]
    public void BuildProfile_WatchedEpisode_ParentSeriesWithoutTmdb_LeavesSeriesTmdbIdZero()
    {
        // When the parent series carries no TMDb id, SeriesTmdbId stays 0 so no (0, "tv") key is built.
        var user = CreateTestUser("heidi");
        _mockUserManager.Setup(m => m.GetUserById(user.Id)).Returns(user);
        var seriesId = Guid.NewGuid();
        var episode = new Episode { Id = Guid.NewGuid(), Name = "S01E01", SeriesId = seriesId, Genres = OwnEpisodeGenres, RunTimeTicks = TimeSpan.FromMinutes(45).Ticks };
        var series = new Series { Id = seriesId, Name = "Untagged Show", Genres = ParentSeriesGenres };
        _mockLibraryManager
            .SetupSequence(m => m.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { episode })
            .Returns(new List<BaseItem> { series });
        _mockUserDataManager
            .Setup(m => m.GetUserData(user, It.IsAny<BaseItem>()))
            .Returns(new UserItemData { Key = "ep-key", Played = true, PlayCount = 1, LastPlayedDate = DateTime.UtcNow });

        var profile = _service.GetUserWatchProfile(user.Id);

        Assert.NotNull(profile);
        var watched = Assert.Single(profile!.WatchedItems, w => w.ItemId == episode.Id);
        Assert.Equal(0, watched.SeriesTmdbId);
    }

    [Fact]
    public void BuildProfile_WatchedMovie_LeavesSeriesTmdbIdZero()
    {
        // A movie is not an episode, so it never resolves a parent-series TMDb id.
        var user = CreateTestUser("ida");
        _mockUserManager.Setup(m => m.GetUserById(user.Id)).Returns(user);
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Solo Film", Genres = OwnEpisodeGenres, RunTimeTicks = TimeSpan.FromMinutes(100).Ticks };
        movie.ProviderIds["Tmdb"] = "550";
        _mockLibraryManager
            .SetupSequence(m => m.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { movie })
            .Returns(new List<BaseItem>());
        _mockUserDataManager
            .Setup(m => m.GetUserData(user, It.IsAny<BaseItem>()))
            .Returns(new UserItemData { Key = "mv-key", Played = true, PlayCount = 1, LastPlayedDate = DateTime.UtcNow });

        var profile = _service.GetUserWatchProfile(user.Id);

        Assert.NotNull(profile);
        var watched = Assert.Single(profile!.WatchedItems, w => w.ItemId == movie.Id);
        Assert.Equal(0, watched.SeriesTmdbId);
        Assert.Equal(550, watched.TmdbId);
    }

    [Fact]
    public void BuildProfile_GenreDistribution_CountsCorrectly()
    {
        var user = CreateTestUser("charlie");
        _mockUserManager.Setup(m => m.GetUserById(user.Id)).Returns(user);
        var movie1 = new Movie { Id = Guid.NewGuid(), Name = "Action Movie", Genres = new[] { "Action", "Thriller" } };
        var movie2 = new Movie { Id = Guid.NewGuid(), Name = "Action Comedy", Genres = new[] { "Action", "Comedy" } };
        _mockLibraryManager.Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(new List<BaseItem> { movie1, movie2 });
        _mockUserDataManager
            .Setup(m => m.GetUserData(user, It.IsAny<BaseItem>()))
            .Returns(new UserItemData { Key = "genre-key", Played = true, PlayCount = 1, LastPlayedDate = DateTime.UtcNow });
        var profile = _service.GetUserWatchProfile(user.Id);
        Assert.NotNull(profile);
        Assert.Equal(2, profile!.GenreDistribution["Action"]);
        Assert.Equal(1, profile.GenreDistribution["Thriller"]);
        Assert.Equal(1, profile.GenreDistribution["Comedy"]);
    }

    [Fact]
    public void BuildProfile_UnplayedItems_AreExcluded()
    {
        var user = CreateTestUser("dave");
        _mockUserManager.Setup(m => m.GetUserById(user.Id)).Returns(user);
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Unwatched Movie", Genres = new[] { "Horror" } };
        _mockLibraryManager.Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(new List<BaseItem> { movie });
        _mockUserDataManager
            .Setup(m => m.GetUserData(user, movie))
            .Returns(new UserItemData { Key = "unplayed-key", Played = false, PlayCount = 0, PlaybackPositionTicks = 0, IsFavorite = false });
        var profile = _service.GetUserWatchProfile(user.Id);
        Assert.NotNull(profile);
        Assert.Empty(profile!.WatchedItems);
        Assert.Equal(0, profile.WatchedMovieCount);
    }

    // The three tests below explicitly stub GetUserDataBatch so LookupUserData exercises the "valid batch present" branch (lookup is not null) rather than falling back to per-item GetUserData via Moq's implicit null default.

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BuildProfile_CancelledCollectionQueryPropagatesBeforeReadingUserData(bool batch)
    {
        var user = CreateTestUser("cancelled collection");
        _mockUserManager.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        _mockUserManager.Setup(manager => manager.GetUsers()).Returns([user]);
        var movie = new Movie { Id = Guid.NewGuid(), ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "123", ["TmdbCollection"] = "123" } };
        var cancellation = new OperationCanceledException("collection query cancelled");
        _mockLibraryManager.SetupSequence(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([movie]).Returns([]).Throws(cancellation);

        var thrown = batch
            ? Assert.Throws<OperationCanceledException>(() => _service.GetAllUserWatchProfiles())
            : Assert.Throws<OperationCanceledException>(() => _service.GetUserWatchProfile(user.Id));
        Assert.Same(cancellation, thrown);

        _mockUserDataManager.Verify(manager => manager.GetUserData(user, It.IsAny<BaseItem>()), Times.Never);
        _mockUserDataManager.Verify(manager => manager.GetUserDataBatch(It.IsAny<IReadOnlyList<BaseItem>>(), user), Times.Never);
    }

    [Fact]
    public void BuildProfile_CancelledLinkedCollectionQueryPropagatesBeforeReadingUserData()
    {
        var user = CreateTestUser("cancelled membership");
        _mockUserManager.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var movie = new Movie { Id = Guid.NewGuid(), ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "123", ["TmdbCollection"] = "123" } };
        var collection = new BoxSet { Id = Guid.NewGuid(), ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "123" } };
        _mockLibraryManager.SetupSequence(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([movie]).Returns([]).Returns([collection]);
        var linked = new Mock<ILinkedChildrenService>();
        var cancellation = new OperationCanceledException("membership query cancelled");
        linked.Setup(service => service.GetLinkedChildrenIds(collection.Id, (int)MediaBrowser.Controller.Entities.LinkedChildType.Manual)).Throws(cancellation);
        var service = new WatchHistoryService(_mockLibraryManager.Object, _mockConfigService.Object, _mockUserManager.Object, _mockUserDataManager.Object, _mockPluginLog.Object, _mockLogger.Object, linked.Object);

        Assert.Same(cancellation, Assert.Throws<OperationCanceledException>(() => service.GetUserWatchProfile(user.Id)));

        _mockUserDataManager.Verify(manager => manager.GetUserData(user, It.IsAny<BaseItem>()), Times.Never);
        _mockUserDataManager.Verify(manager => manager.GetUserDataBatch(It.IsAny<IReadOnlyList<BaseItem>>(), user), Times.Never);
    }

    [Fact]
    public void BuildProfile_DuplicateUnrelatedItemIdsDoNotEraseTheBatchedCollectionIdentity()
    {
        var user = CreateTestUser("duplicate ids");
        _mockUserManager.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var movie = new Movie { Id = Guid.NewGuid(), ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "123", ["TmdbCollection"] = "123" } };
        var unrelated = new Movie { Id = Guid.NewGuid() };
        var collection = new BoxSet { Id = Guid.NewGuid(), ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "123" }, LinkedChildren = [LinkedChild.Create(movie)] };
        _mockLibraryManager.SetupSequence(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([movie, unrelated, unrelated]).Returns([]).Returns([collection]);
        _mockUserDataManager.Setup(manager => manager.GetUserData(user, movie)).Returns(new UserItemData { Key = "watched", Played = true });

        var watched = Assert.Single(_service.GetUserWatchProfile(user.Id)!.WatchedItems);

        Assert.Equal(123, watched.TmdbCollectionId);
        Assert.True(watched.Played);
    }

    [Fact]
    public void BuildProfile_UnavailableCollectionRoster_KeepsHistoryWithoutConfirmingAmbiguousIds()
    {
        var user = CreateTestUser("collection");
        _mockUserManager.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var movie = new Movie { Id = Guid.NewGuid(), ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "123", ["TmdbCollection"] = "123" } };
        _mockLibraryManager.SetupSequence(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([movie]).Returns([]).Throws(new InvalidOperationException("roster unavailable"));
        _mockUserDataManager.Setup(manager => manager.GetUserData(user, movie)).Returns(new UserItemData { Key = "watched", Played = true });
        var watched = Assert.Single(_service.GetUserWatchProfile(user.Id)!.WatchedItems);
        Assert.Equal(0, watched.TmdbCollectionId);
        Assert.True(watched.Played);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void CanonicalCollectionCaptureInfersMissingIdsWithoutDependingOnAnUnrelatedSelfValuedMovie(bool unrelatedSelfId)
    {
        var user = CreateTestUser("collection inference");
        var movie = new Movie { Id = Guid.NewGuid(), ProviderIds = new() { ["Tmdb"] = "701" } };
        var other = new Movie { Id = Guid.NewGuid(), ProviderIds = new() { ["Tmdb"] = "702" } };
        if (unrelatedSelfId) other.ProviderIds["TmdbCollection"] = "702";
        var box = new BoxSet { Id = Guid.NewGuid(), ProviderIds = new() { ["Tmdb"] = "991" }, LinkedChildren = [LinkedChild.Create(movie)] };
        _mockLibraryManager.Setup(manager => manager.GetItemList(It.Is<InternalItemsQuery>(query => query.IncludeItemTypes.Contains(BaseItemKind.BoxSet)))).Returns([box]);
        _mockUserDataManager.Setup(manager => manager.GetUserData(user, movie)).Returns(new UserItemData { Key = "watched", Played = true, LastPlayedDate = new DateTime(2026, 11, 20, 0, 0, 0, DateTimeKind.Utc) });
        var row = Assert.Single(_service.BuildProfile(user, [movie, other], []).WatchedItems);
        Assert.Equal(991, row.TmdbCollectionId);
        Assert.Equal(701, row.TmdbId);
        Assert.Null(row.TmdbCollectionName);
        Assert.Equal(new DateTime(2026, 11, 20, 0, 0, 0, DateTimeKind.Utc), row.LastPlayedDate);
        _mockLibraryManager.Verify(manager => manager.GetItemList(It.Is<InternalItemsQuery>(query => query.IncludeItemTypes.Contains(BaseItemKind.BoxSet))), Times.Once);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void BuildProfile_AuthoritativeCollectionIdentityAndRosterFailure(bool unavailable)
    {
        var user = CreateTestUser("collection");
        _mockUserManager.Setup(manager => manager.GetUserById(user.Id)).Returns(user);
        var movie = new Movie { Id = Guid.NewGuid(), ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "123", ["TmdbCollection"] = "123" } };
        var collection = new BoxSet { Id = Guid.NewGuid(), ProviderIds = new Dictionary<string, string> { ["Tmdb"] = "123" } };
        _mockLibraryManager.SetupSequence(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([movie]).Returns([]).Returns([collection]);
        _mockUserDataManager.Setup(manager => manager.GetUserData(user, movie)).Returns(new UserItemData { Key = "watched", Played = true });
        var linked = new Mock<ILinkedChildrenService>();
        if (unavailable)
        {
            linked.Setup(service => service.GetLinkedChildrenIds(collection.Id, (int)MediaBrowser.Controller.Entities.LinkedChildType.Manual)).Throws(new InvalidOperationException("unavailable"));
        }
        else
        {
            linked.Setup(service => service.GetLinkedChildrenIds(collection.Id, (int)MediaBrowser.Controller.Entities.LinkedChildType.Manual)).Returns([movie.Id]);
        }

        var service = new WatchHistoryService(_mockLibraryManager.Object, _mockConfigService.Object, _mockUserManager.Object, _mockUserDataManager.Object, _mockPluginLog.Object, _mockLogger.Object, linked.Object);
        var watched = Assert.Single(service.GetUserWatchProfile(user.Id)!.WatchedItems);
        Assert.Equal(unavailable ? 0 : 123, watched.TmdbCollectionId);
        linked.Verify(provider => provider.GetLinkedChildrenIds(collection.Id, (int)MediaBrowser.Controller.Entities.LinkedChildType.Manual), Times.Once);
    }

    [Fact]
    public void BuildProfile_FavoriteSeries_AddsSyntheticWatchedItemAndFavoriteId()
    {
        var user = CreateTestUser("alice");
        _mockUserManager.Setup(m => m.GetUserById(user.Id)).Returns(user);
        var series = new Series
        {
            Id = Guid.NewGuid(),
            Name = "Fav Show",
            Studios = ["Favorite Studio"],
            Tags = ["series-owned tag"],
            Genres = new[] { "Sci-Fi", "Drama" },
            ProductionYear = 2020,
            CommunityRating = 8.5f
        };
        _mockLibraryManager
            .SetupSequence(m => m.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem>())
            .Returns(new List<BaseItem> { series });
        var seriesUserData = new UserItemData { Key = "series-fav-key", Played = false, PlayCount = 0, IsFavorite = true };

        // Populate the batch dict with the series' UserData under its Id key so the
        // "valid batch" branch of LookupUserData is exercised.
        _mockUserDataManager
            .Setup(m => m.GetUserDataBatch(It.IsAny<IReadOnlyList<BaseItem>>(), user))
            .Returns((IReadOnlyList<BaseItem> items, Jellyfin.Database.Implementations.Entities.User _) =>
            {
                var dict = new Dictionary<Guid, UserItemData>();
                if (items.Any(i => i.Id == series.Id))
                {
                    dict[series.Id] = seriesUserData;
                }
                return dict;
            });
        // Defence-in-depth: if the batch path ever regresses the fallback still returns real data.
        _mockUserDataManager.Setup(m => m.GetUserData(user, series)).Returns(seriesUserData);

        var profile = _service.GetUserWatchProfile(user.Id);
        Assert.NotNull(profile);
        Assert.Contains(series.Id, profile!.FavoriteSeriesIds);
        Assert.Equal(1, profile.FavoriteCount);
        Assert.Contains(profile.WatchedItems, w => w.ItemId == series.Id && w.IsFavorite);
        var favorite = Assert.Single(profile.WatchedItems, item => item.ItemId == series.Id);
        Assert.Equal(["Favorite Studio"], favorite.Studios);
        Assert.Equal(["series-owned tag"], favorite.Tags);
        Assert.Equal(1, profile.GenreDistribution["Sci-Fi"]);
        Assert.Equal(1, profile.GenreDistribution["Drama"]);
        _mockUserDataManager.Verify(
            m => m.GetUserDataBatch(It.IsAny<IReadOnlyList<BaseItem>>(), user),
            Times.AtLeastOnce);
    }

    [Fact]
    public void BuildProfile_FavoriteSeries_SeedsSeriesTmdbIdOnSyntheticItem()
    {
        // A favorited-but-unwatched series must carry its own TMDb id so a duplicate library entry
        // of the same show (a second copy with a different Jellyfin Guid) is excluded by the
        // provider-id fallback, the same way a watched series contributes its key.
        var user = CreateTestUser("alice");
        _mockUserManager.Setup(m => m.GetUserById(user.Id)).Returns(user);
        const int seriesTmdbId = 1396;
        var series = new Series
        {
            Id = Guid.NewGuid(),
            Name = "Fav Show",
            Genres = new[] { "Sci-Fi", "Drama" },
            ProductionYear = 2020,
            CommunityRating = 8.5f,
            ProviderIds = new Dictionary<string, string>
            {
                ["Tmdb"] = seriesTmdbId.ToString(System.Globalization.CultureInfo.InvariantCulture)
            }
        };
        _mockLibraryManager
            .SetupSequence(m => m.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem>())
            .Returns(new List<BaseItem> { series });
        var seriesUserData = new UserItemData { Key = "series-fav-key", Played = false, PlayCount = 0, IsFavorite = true };
        _mockUserDataManager
            .Setup(m => m.GetUserDataBatch(It.IsAny<IReadOnlyList<BaseItem>>(), user))
            .Returns((IReadOnlyList<BaseItem> items, Jellyfin.Database.Implementations.Entities.User _) =>
            {
                var dict = new Dictionary<Guid, UserItemData>();
                if (items.Any(i => i.Id == series.Id))
                {
                    dict[series.Id] = seriesUserData;
                }
                return dict;
            });
        _mockUserDataManager.Setup(m => m.GetUserData(user, series)).Returns(seriesUserData);

        var profile = _service.GetUserWatchProfile(user.Id);
        Assert.NotNull(profile);
        var synthetic = Assert.Single(profile!.WatchedItems, w => w.ItemId == series.Id);
        Assert.Equal(seriesTmdbId, synthetic.TmdbId);
        Assert.Equal(seriesTmdbId, synthetic.SeriesTmdbId);
    }

    [Fact]
    public void BuildProfile_NonFavoriteSeries_IsIgnored()
    {
        var user = CreateTestUser("bob");
        _mockUserManager.Setup(m => m.GetUserById(user.Id)).Returns(user);
        var series = new Series { Id = Guid.NewGuid(), Name = "Just A Show", Genres = new[] { "Comedy" } };
        _mockLibraryManager
            .SetupSequence(m => m.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem>())
            .Returns(new List<BaseItem> { series });
        var seriesUserData = new UserItemData { Key = "series-key", Played = false, PlayCount = 0, IsFavorite = false };

        _mockUserDataManager
            .Setup(m => m.GetUserDataBatch(It.IsAny<IReadOnlyList<BaseItem>>(), user))
            .Returns((IReadOnlyList<BaseItem> items, Jellyfin.Database.Implementations.Entities.User _) =>
            {
                var dict = new Dictionary<Guid, UserItemData>();
                if (items.Any(i => i.Id == series.Id))
                {
                    dict[series.Id] = seriesUserData;
                }
                return dict;
            });
        _mockUserDataManager.Setup(m => m.GetUserData(user, series)).Returns(seriesUserData);

        var profile = _service.GetUserWatchProfile(user.Id);
        Assert.NotNull(profile);
        Assert.Empty(profile!.FavoriteSeriesIds);
        Assert.Equal(0, profile.FavoriteCount);
        Assert.DoesNotContain(profile.WatchedItems, w => w.ItemId == series.Id);
        _mockUserDataManager.Verify(
            m => m.GetUserDataBatch(It.IsAny<IReadOnlyList<BaseItem>>(), user),
            Times.AtLeastOnce);
    }

    [Fact]
    public void BuildProfile_NullSeriesUserData_IsIgnored()
    {
        // Contract for batch refactor: a series that has no entry in the batch dictionary (batch itself is non-null, key is simply missing) must produce the exact same skip-behavior as the pre-batch GetUserData returning null.
        var user = CreateTestUser("charlie");
        _mockUserManager.Setup(m => m.GetUserById(user.Id)).Returns(user);
        var series = new Series { Id = Guid.NewGuid(), Name = "Ghost Show", Genres = new[] { "Horror" } };
        _mockLibraryManager
            .SetupSequence(m => m.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem>())
            .Returns(new List<BaseItem> { series });

        // Batch returns an empty dictionary - the "missing key" case, distinct from a null batch.
        _mockUserDataManager
            .Setup(m => m.GetUserDataBatch(It.IsAny<IReadOnlyList<BaseItem>>(), user))
            .Returns(new Dictionary<Guid, UserItemData>());
        _mockUserDataManager.Setup(m => m.GetUserData(user, series)).Returns((UserItemData?)null);

        var profile = _service.GetUserWatchProfile(user.Id);
        Assert.NotNull(profile);
        Assert.Empty(profile!.FavoriteSeriesIds);
        Assert.Equal(0, profile.FavoriteCount);
        _mockUserDataManager.Verify(
            m => m.GetUserDataBatch(It.IsAny<IReadOnlyList<BaseItem>>(), user),
            Times.AtLeastOnce);
    }

    // Locks in the same contract that SimilarityComputerTests enforces for GetPeopleNamesByItems: non-cancellation failures degrade gracefully to per-item GetUserData, but OperationCanceledException must propagate.

    /// <summary>
    ///     Verifies that a complete batch avoids per-item calls and a null batch preserves the fallback.
    /// </summary>
    /// <param name="returnNullBatch">Whether the batch API returns null.</param>
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void GetUserWatchProfile_BatchDictionaryOrNull_PreservesLookupBehavior(bool returnNullBatch)
    {
        var user = CreateTestUser("alice");
        _mockUserManager.Setup(m => m.GetUserById(user.Id)).Returns(user);
        var movie = new Movie { Id = Guid.NewGuid(), Name = "BatchMovie", Genres = ["Drama"] };
        var userData = new UserItemData { Key = "batch-movie-key", Played = true, PlayCount = 1 };
        _mockLibraryManager
            .SetupSequence(m => m.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { movie })
            .Returns(new List<BaseItem>());
        Dictionary<Guid, UserItemData>? batch = returnNullBatch ? null : new() { [movie.Id] = userData };
        _mockUserDataManager
            .Setup(m => m.GetUserDataBatch(It.IsAny<IReadOnlyList<BaseItem>>(), user))
            .Returns(batch!); // Exercise the runtime null case despite Jellyfin's non-null annotation.
        _mockUserDataManager.Setup(m => m.GetUserData(user, movie)).Returns(userData);

        var profile = _service.GetUserWatchProfile(user.Id);

        Assert.NotNull(profile);
        Assert.Equal(1, profile.WatchedMovieCount);
        Assert.Equal(movie.Id, Assert.Single(profile.WatchedItems).ItemId);
        _mockUserDataManager.Verify(
            m => m.GetUserData(user, movie),
            returnNullBatch ? Times.AtLeastOnce() : Times.Never());
    }

    [Fact]
    public void GetUserWatchProfile_BatchApiThrows_FallsBackToPerItemGetUserData()
    {
        // If GetUserDataBatch throws a non-cancellation exception (e.g. an obscure Jellyfin runtime error), the profile build must fall back to per-item GetUserData so it never regresses below the pre-batch baseline.
        var user = CreateTestUser("alice");
        _mockUserManager.Setup(m => m.GetUserById(user.Id)).Returns(user);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "BatchThrowsMovie",
            RunTimeTicks = TimeSpan.FromMinutes(90).Ticks,
            Genres = ["Drama"]
        };
        _mockLibraryManager
            .SetupSequence(m => m.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { movie })
            .Returns(new List<BaseItem>());
        _mockUserDataManager
            .Setup(m => m.GetUserDataBatch(It.IsAny<IReadOnlyList<BaseItem>>(), user))
            .Throws(new InvalidOperationException("batch API unavailable"));
        _mockUserDataManager
            .Setup(m => m.GetUserData(user, movie))
            .Returns(new UserItemData
            {
                Key = Guid.NewGuid().ToString("N"),
                Played = true,
                PlayCount = 1,
                LastPlayedDate = DateTime.UtcNow
            });

        var profile = _service.GetUserWatchProfile(user.Id);
        Assert.NotNull(profile);
        Assert.Equal(1, profile!.WatchedMovieCount);
        // Fallback path was exercised: per-item GetUserData was called.
        _mockUserDataManager.Verify(m => m.GetUserData(user, movie), Times.AtLeastOnce);
    }

    [Fact]
    public void GetUserWatchProfile_BatchApiCancelled_PropagatesWithoutFallback()
    {
        // OperationCanceledException from GetUserDataBatch must propagate to the caller. Per-item fallback must NOT be invoked once cancellation was requested.
        var user = CreateTestUser("alice");
        _mockUserManager.Setup(m => m.GetUserById(user.Id)).Returns(user);
        var movie = new Movie { Id = Guid.NewGuid(), Name = "CancelledMovie" };
        _mockLibraryManager
            .Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { movie });
        _mockUserDataManager
            .Setup(m => m.GetUserDataBatch(It.IsAny<IReadOnlyList<BaseItem>>(), user))
            .Throws(new OperationCanceledException());

        Assert.Throws<OperationCanceledException>(() => _service.GetUserWatchProfile(user.Id));

        // Per-item fallback must NOT have been invoked once cancellation was signalled.
        _mockUserDataManager.Verify(
            m => m.GetUserData(It.IsAny<Jellyfin.Database.Implementations.Entities.User>(), It.IsAny<BaseItem>()),
            Times.Never);
    }

    // BuildPeopleProfile / AggregatePeopleFromItem - actor/director aggregation

    [Fact]
    public void BuildProfile_MovieWithActorsAndDirectors_PopulatesPeopleProfile()
    {
        // Verifies the happy path of AggregatePeopleFromItem: actors under the top-billed
        // cap (5) plus directors under the max cap (5) are all counted.
        var user = CreateTestUser("alice");
        _mockUserManager.Setup(m => m.GetUserById(user.Id)).Returns(user);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "Inception",
            RunTimeTicks = TimeSpan.FromMinutes(148).Ticks
        };
        _mockLibraryManager.Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { movie });
        _mockUserDataManager.Setup(m => m.GetUserData(user, movie))
            .Returns(new UserItemData { Key = "k", Played = true, PlayCount = 1 });
        _mockLibraryManager.Setup(m => m.GetPeople(movie)).Returns(new List<PersonInfo>
        {
            new() { Name = "Leonardo DiCaprio", Type = PersonKind.Actor },
            new() { Name = "Joseph Gordon-Levitt", Type = PersonKind.Actor },
            new() { Name = "Christopher Nolan", Type = PersonKind.Director }
        });

        var profile = _service.GetUserWatchProfile(user.Id);

        Assert.NotNull(profile);
        Assert.Equal(1, profile!.PeopleProfile["Leonardo DiCaprio"]);
        Assert.Equal(1, profile.PeopleProfile["Joseph Gordon-Levitt"]);
        Assert.Equal(1, profile.PeopleProfile["Christopher Nolan"]);
    }

    [Fact]
    public void BuildProfile_ActorsExceedTopBilledCap_OnlyFirstFiveAreCounted()
    {
        // BUG SURFACE: without the top-billed cap, a movie with 30 credited extras would flood PeopleProfile and dilute genuine actor-preference signals.
        var user = CreateTestUser("bob");
        _mockUserManager.Setup(m => m.GetUserById(user.Id)).Returns(user);
        var movie = new Movie { Id = Guid.NewGuid(), Name = "BigCast", RunTimeTicks = 1 };
        _mockLibraryManager.Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { movie });
        _mockUserDataManager.Setup(m => m.GetUserData(user, movie))
            .Returns(new UserItemData { Key = "k", Played = true, PlayCount = 1 });
        _mockLibraryManager.Setup(m => m.GetPeople(movie)).Returns(new List<PersonInfo>
        {
            new() { Name = "Actor1", Type = PersonKind.Actor },
            new() { Name = "Actor2", Type = PersonKind.Actor },
            new() { Name = "Actor3", Type = PersonKind.Actor },
            new() { Name = "Actor4", Type = PersonKind.Actor },
            new() { Name = "Actor5", Type = PersonKind.Actor },
            new() { Name = "Actor6-Extra", Type = PersonKind.Actor }, // should be excluded
            new() { Name = "Actor7-Extra", Type = PersonKind.Actor }  // should be excluded
        });

        var profile = _service.GetUserWatchProfile(user.Id);

        Assert.NotNull(profile);
        Assert.Equal(5, profile!.PeopleProfile.Count);
        Assert.DoesNotContain("Actor6-Extra", profile.PeopleProfile.Keys);
        Assert.DoesNotContain("Actor7-Extra", profile.PeopleProfile.Keys);
    }

    [Fact]
    public void BuildProfile_DuplicateItemId_DeduplicatesWatchEvidenceAndPeople()
    {
        // The same item id twice (overlapping movie/series queries) must not
        // create a second watch, genre vote, runtime contribution or people signal.
        var user = CreateTestUser("dupe");
        _mockUserManager.Setup(m => m.GetUserById(user.Id)).Returns(user);
        var sharedId = Guid.NewGuid();
        var movieA = new Movie { Id = sharedId, Name = "A", Path = "/media/movie.mkv", RunTimeTicks = 1, Genres = ["Drama"] };
        var movieB = new Movie { Id = sharedId, Name = "B", Path = "/media/movie.mkv", RunTimeTicks = 1, Genres = ["Drama"] };
        _mockLibraryManager.Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { movieA, movieB });
        _mockUserDataManager.Setup(m => m.GetUserData(user, It.IsAny<BaseItem>()))
            .Returns(new UserItemData { Key = "k", Played = true, PlayCount = 1 });
        _mockLibraryManager.Setup(m => m.GetPeople(It.IsAny<BaseItem>())).Returns(new List<PersonInfo>
        {
            new() { Name = "Jane Smith", Type = PersonKind.Actor }
        });

        var profile = _service.GetUserWatchProfile(user.Id);

        Assert.NotNull(profile);
        Assert.Equal(1, profile!.PeopleProfile["Jane Smith"]);
        Assert.Single(profile.WatchedItems);
        Assert.Equal(1, profile.WatchedMovieCount);
        Assert.Equal(1, profile.TotalWatchTimeTicks);
        Assert.Equal(1, profile.GenreDistribution["Drama"]);
    }

    [Fact]
    public void BuildProfile_PeopleWithBlankOrDuplicateNames_AreDeduplicated()
    {
        // BUG SURFACE: a person credited twice under the same name (e.g. director AND producer with only one Director role) should count exactly once.
        var user = CreateTestUser("charlie");
        _mockUserManager.Setup(m => m.GetUserById(user.Id)).Returns(user);
        var movie = new Movie { Id = Guid.NewGuid(), Name = "DupeCast", RunTimeTicks = 1 };
        _mockLibraryManager.Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { movie });
        _mockUserDataManager.Setup(m => m.GetUserData(user, movie))
            .Returns(new UserItemData { Key = "k", Played = true, PlayCount = 1 });
        _mockLibraryManager.Setup(m => m.GetPeople(movie)).Returns(new List<PersonInfo>
        {
            new() { Name = "Jane Smith", Type = PersonKind.Actor },
            new() { Name = "Jane Smith", Type = PersonKind.Director }, // duplicate name
            new() { Name = "   ", Type = PersonKind.Actor },           // whitespace
            new() { Name = null!, Type = PersonKind.Director }         // null
        });

        var profile = _service.GetUserWatchProfile(user.Id);

        Assert.NotNull(profile);
        Assert.Single(profile!.PeopleProfile);
        Assert.Equal(1, profile.PeopleProfile["Jane Smith"]);
    }

    [Fact]
    public void BuildProfile_WriterAndProducer_ExcludedFromPeopleProfile()
    {
        // Only Actor + Director count in the recommendation signal. Writers, producers,
        // composers etc. must be silently dropped.
        var user = CreateTestUser("dave");
        _mockUserManager.Setup(m => m.GetUserById(user.Id)).Returns(user);
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Crew", RunTimeTicks = 1 };
        _mockLibraryManager.Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { movie });
        _mockUserDataManager.Setup(m => m.GetUserData(user, movie))
            .Returns(new UserItemData { Key = "k", Played = true, PlayCount = 1 });
        _mockLibraryManager.Setup(m => m.GetPeople(movie)).Returns(new List<PersonInfo>
        {
            new() { Name = "The Actor", Type = PersonKind.Actor },
            new() { Name = "The Writer", Type = PersonKind.Writer },
            new() { Name = "The Producer", Type = PersonKind.Producer },
            new() { Name = "The Composer", Type = PersonKind.Composer }
        });

        var profile = _service.GetUserWatchProfile(user.Id);

        Assert.NotNull(profile);
        Assert.Single(profile!.PeopleProfile);
        Assert.Contains("The Actor", profile.PeopleProfile.Keys);
        Assert.DoesNotContain("The Writer", profile.PeopleProfile.Keys);
        Assert.DoesNotContain("The Producer", profile.PeopleProfile.Keys);
    }

    [Fact]
    public void BuildProfile_GetPeopleThrows_SkipsItemGracefully()
    {
        // BUG SURFACE: a corrupted library entry that makes GetPeople throw must NOT
        // abort profile building - it should skip only the affected item.
        var user = CreateTestUser("eve");
        _mockUserManager.Setup(m => m.GetUserById(user.Id)).Returns(user);
        var goodMovie = new Movie { Id = Guid.NewGuid(), Name = "Good", RunTimeTicks = 1 };
        var badMovie = new Movie { Id = Guid.NewGuid(), Name = "Corrupt", RunTimeTicks = 1 };

        _mockLibraryManager.Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { goodMovie, badMovie });
        _mockUserDataManager.Setup(m => m.GetUserData(user, It.IsAny<BaseItem>()))
            .Returns(new UserItemData { Key = "k", Played = true, PlayCount = 1 });

        _mockLibraryManager.Setup(m => m.GetPeople(goodMovie)).Returns(new List<PersonInfo>
        {
            new() { Name = "Working Actor", Type = PersonKind.Actor }
        });
        _mockLibraryManager.Setup(m => m.GetPeople(badMovie))
            .Throws(new InvalidOperationException("corrupted metadata"));

        var profile = _service.GetUserWatchProfile(user.Id);

        Assert.NotNull(profile);
        // Good movie's actor is present; bad movie's failure did not abort the scan.
        Assert.Contains("Working Actor", profile!.PeopleProfile.Keys);
        Assert.Equal(2, profile.WatchedItems.Count);
    }

    [Fact]
    public void BuildProfile_GetPeopleCancelled_PropagatesOperationCanceled()
    {
        // OperationCanceledException must propagate - parity contract with
        // SimilarityComputer.BuildCandidatePeopleLookup.
        var user = CreateTestUser("frank");
        _mockUserManager.Setup(m => m.GetUserById(user.Id)).Returns(user);
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Cancelled", RunTimeTicks = 1 };
        _mockLibraryManager.Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { movie });
        _mockUserDataManager.Setup(m => m.GetUserData(user, movie))
            .Returns(new UserItemData { Key = "k", Played = true, PlayCount = 1 });
        _mockLibraryManager.Setup(m => m.GetPeople(movie))
            .Throws(new OperationCanceledException());

        Assert.Throws<OperationCanceledException>(() => _service.GetUserWatchProfile(user.Id));
    }

    [Fact]
    public void BuildProfile_EpisodeWatched_UsesSeriesLevelPeopleAggregation()
    {
        // For episodes, people are aggregated at the series level to avoid over-counting guest actors who appear in every episode.
        var user = CreateTestUser("gina");
        _mockUserManager.Setup(m => m.GetUserById(user.Id)).Returns(user);
        var seriesId = Guid.NewGuid();
        var series = new Series { Id = seriesId, Name = "Breaking Bad" };
        var ep1 = new Episode
        {
            Id = Guid.NewGuid(),
            Name = "Pilot",
            SeriesId = seriesId,
            RunTimeTicks = TimeSpan.FromMinutes(45).Ticks
        };
        var ep2 = new Episode
        {
            Id = Guid.NewGuid(),
            Name = "Episode 2",
            SeriesId = seriesId,
            RunTimeTicks = TimeSpan.FromMinutes(45).Ticks
        };

        _mockLibraryManager
            .SetupSequence(m => m.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { ep1, ep2 })
            .Returns(new List<BaseItem> { series });
        _mockUserDataManager.Setup(m => m.GetUserData(user, It.IsAny<BaseItem>()))
            .Returns(new UserItemData { Key = "k", Played = true, PlayCount = 1 });

        _mockLibraryManager.Setup(m => m.GetPeople(series)).Returns(new List<PersonInfo>
        {
            new() { Name = "Bryan Cranston", Type = PersonKind.Actor },
            new() { Name = "Aaron Paul", Type = PersonKind.Actor }
        });
        // Episode-level GetPeople should NOT be called for people aggregation.
        _mockLibraryManager.Setup(m => m.GetPeople(It.Is<BaseItem>(i => i is Episode)))
            .Returns(new List<PersonInfo>());

        var profile = _service.GetUserWatchProfile(user.Id);

        Assert.NotNull(profile);
        // The series' people appear ONCE despite two episodes being watched.
        Assert.Equal(1, profile!.PeopleProfile["Bryan Cranston"]);
        Assert.Equal(1, profile.PeopleProfile["Aaron Paul"]);
        _mockLibraryManager.Verify(m => m.GetPeople(series), Times.Once);
        // Strengthened contract: GetPeople must NEVER be queried for an Episode. Returning an empty list from the episode setup above would let a regression pass silently (queried but happens to return nothing = same outward result).
        _mockLibraryManager.Verify(
            m => m.GetPeople(It.Is<BaseItem>(i => i is Episode)),
            Times.Never);
    }

    [Fact]
    public void BuildProfile_PartiallyWatchedItem_BelowThreshold_ExcludedFromPeople()
    {
        // Items with < 15% playback progress are considered "abandoned" and must NOT
        // contribute to the PeopleProfile - a bounced-off show should not shape preferences.
        var user = CreateTestUser("hank");
        _mockUserManager.Setup(m => m.GetUserById(user.Id)).Returns(user);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "AbandonedFilm",
            RunTimeTicks = TimeSpan.FromMinutes(120).Ticks
        };
        _mockLibraryManager.Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { movie });
        _mockUserDataManager.Setup(m => m.GetUserData(user, movie))
            .Returns(new UserItemData
            {
                Key = "k",
                Played = false,
                IsFavorite = false,
                // 5 minutes / 120 = 4% - well below the 15% "significant progress" threshold
                PlaybackPositionTicks = TimeSpan.FromMinutes(5).Ticks
            });
        _mockLibraryManager.Setup(m => m.GetPeople(movie)).Returns(new List<PersonInfo>
        {
            new() { Name = "Should Not Appear", Type = PersonKind.Actor }
        });

        var profile = _service.GetUserWatchProfile(user.Id);

        Assert.NotNull(profile);
        Assert.DoesNotContain("Should Not Appear", profile!.PeopleProfile.Keys);
    }

    [Fact]
    public void BuildProfile_PartiallyWatchedItem_AboveThreshold_IncludedInPeople()
    {
        // Items with >= 15% playback progress are treated as meaningful exposure and
        // DO contribute to PeopleProfile even though `Played` is false.
        var user = CreateTestUser("ivy");
        _mockUserManager.Setup(m => m.GetUserById(user.Id)).Returns(user);
        var movie = new Movie
        {
            Id = Guid.NewGuid(),
            Name = "InProgress",
            RunTimeTicks = TimeSpan.FromMinutes(100).Ticks
        };
        _mockLibraryManager.Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { movie });
        _mockUserDataManager.Setup(m => m.GetUserData(user, movie))
            .Returns(new UserItemData
            {
                Key = "k",
                Played = false,
                IsFavorite = false,
                // 30 minutes / 100 = 30% - well above the 15% threshold
                PlaybackPositionTicks = TimeSpan.FromMinutes(30).Ticks
            });
        _mockLibraryManager.Setup(m => m.GetPeople(movie)).Returns(new List<PersonInfo>
        {
            new() { Name = "Meaningful Actor", Type = PersonKind.Actor }
        });

        var profile = _service.GetUserWatchProfile(user.Id);

        Assert.NotNull(profile);
        Assert.Contains("Meaningful Actor", profile!.PeopleProfile.Keys);
    }

    [Fact]
    public void BuildPeopleProfile_MissingSeriesMetadata_SkipsEpisodeFallback()
    {
        // The original bug: if we had fallen back to episode-level data, we would either (a) count only limited guest cast instead of the full main cast, or (b) double-count people when a synthetic favourite-series row (ItemId == seriesId, SeriesId == null) is processed later and the.
        var user = CreateTestUser("missingSeriesUser");
        _mockUserManager.Setup(m => m.GetUserById(user.Id)).Returns(user);

        var episodeId = Guid.NewGuid();
        var seriesId = Guid.NewGuid();

        var episode = new Episode
        {
            Id = episodeId,
            Name = "Pilot",
            SeriesId = seriesId,
            RunTimeTicks = TimeSpan.FromMinutes(45).Ticks
        };

        // First GetItemList call -> video items (the episode)
        // Second GetItemList call -> series items (empty - series NOT in lookup)
        _mockLibraryManager
            .SetupSequence(m => m.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { episode })
            .Returns(new List<BaseItem>()); // <-- series lookup is empty

        _mockUserDataManager
            .Setup(m => m.GetUserData(user, It.IsAny<BaseItem>()))
            .Returns(new UserItemData { Key = "k", Played = true, PlayCount = 1 });

        // Episode-level people that must NOT appear in the profile when series is missing.
        _mockLibraryManager.Setup(m => m.GetPeople(It.Is<BaseItem>(i => i.Id == episodeId)))
            .Returns(new List<PersonInfo>
            {
                new() { Name = "Guest Actor Only", Type = PersonKind.Actor },
                new() { Name = "Guest Director Only", Type = PersonKind.Director }
            });

        var profile = _service.GetUserWatchProfile(user.Id);

        Assert.NotNull(profile);

        // The episode was played, so it appears in WatchedItems.
        Assert.Contains(profile!.WatchedItems, w => w.ItemId == episodeId && w.Played);

        // But because the series is absent from the series lookup, BuildPeopleProfile skips
        // entirely rather than falling back to episode-level cast data.
        Assert.DoesNotContain("Guest Actor Only", profile.PeopleProfile.Keys);
        Assert.DoesNotContain("Guest Director Only", profile.PeopleProfile.Keys);
        Assert.Empty(profile.PeopleProfile);

        // Confirm GetPeople was never called for the episode (skip path was taken).
        _mockLibraryManager.Verify(
            m => m.GetPeople(It.Is<BaseItem>(i => i.Id == episodeId)),
            Times.Never);
    }

    [Fact]
    public void GetSeriesEpisodeCounts_CountsPlayableEpisodesPerSeries_SkippingPathlessAndOrphans()
    {
        // Two series, mixed playability.
        var seriesA = Guid.NewGuid();
        var seriesB = Guid.NewGuid();

        var episodes = new List<BaseItem>
        {
            new Episode { Id = Guid.NewGuid(), SeriesId = seriesA, Path = "/media/a/s01e01.mkv" },
            new Episode { Id = Guid.NewGuid(), SeriesId = seriesA, Path = "/media/a/s01e02.mkv" },
            // No Path (Arr placeholder before download) - must NOT be counted.
            new Episode { Id = Guid.NewGuid(), SeriesId = seriesA, Path = null },
            new Episode { Id = Guid.NewGuid(), SeriesId = seriesB, Path = "/media/b/s01e01.mkv" },
            // Orphan episode with no SeriesId - must NOT be counted.
            new Episode { Id = Guid.NewGuid(), SeriesId = Guid.Empty, Path = "/media/orphan.mkv" }
        };

        _mockLibraryManager
            .Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(episodes);

        var counts = _service.GetSeriesEpisodeCounts();

        Assert.Equal(2, counts.Count);
        Assert.Equal(2, counts[seriesA]);
        Assert.Equal(1, counts[seriesB]);
        Assert.False(counts.ContainsKey(Guid.Empty));
    }

    [Fact]
    public void BuildProfile_FavoritedPlayedMovieInMainLoop_IncrementsFavoriteCount()
    {
        // A movie favorited directly (not a series-level favorite) must bump FavoriteCount
        // from the main watched-items loop, independent of the series-favorite pass.
        var user = CreateTestUser("alice");
        _mockUserManager.Setup(m => m.GetUserById(user.Id)).Returns(user);
        var movie = new Movie { Id = Guid.NewGuid(), Name = "Fav Movie", RunTimeTicks = 1 };
        _mockLibraryManager
            .SetupSequence(m => m.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { movie })
            .Returns(new List<BaseItem>());
        _mockUserDataManager.Setup(m => m.GetUserData(user, movie))
            .Returns(new UserItemData { Key = "k", Played = true, PlayCount = 1, IsFavorite = true });

        var profile = _service.GetUserWatchProfile(user.Id);

        Assert.NotNull(profile);
        Assert.Equal(1, profile.FavoriteCount);
        Assert.Contains(profile.WatchedItems, w => w.ItemId == movie.Id && w.IsFavorite);
    }

    [Fact]
    public void BuildProfile_FavoriteSeriesGetPeopleThrows_StillAddsSyntheticItem()
    {
        // A non-fatal GetPeople failure on a favorited series must degrade people resolution
        // to empty rather than aborting the profile: the synthetic favorite row still appears.
        var user = CreateTestUser("alice");
        _mockUserManager.Setup(m => m.GetUserById(user.Id)).Returns(user);
        var series = new Series { Id = Guid.NewGuid(), Name = "Fav Show", Genres = new[] { "Drama" } };
        _mockLibraryManager
            .SetupSequence(m => m.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem>())
            .Returns(new List<BaseItem> { series });
        _mockUserDataManager.Setup(m => m.GetUserData(user, series))
            .Returns(new UserItemData { Key = "k", Played = false, IsFavorite = true });
        _mockLibraryManager.Setup(m => m.GetPeople(series))
            .Throws(new InvalidOperationException("corrupted people metadata"));

        var profile = _service.GetUserWatchProfile(user.Id);

        Assert.NotNull(profile);
        Assert.Contains(series.Id, profile.FavoriteSeriesIds);
        var synthetic = Assert.Single(profile.WatchedItems, w => w.ItemId == series.Id && w.IsFavorite);
        Assert.Empty(synthetic.PeopleNames);
    }

    [Fact]
    public void BuildProfile_FavoriteSeriesGetPeopleCancelled_PropagatesOperationCanceled()
    {
        // Cancellation during the favorite-series people resolution must propagate,
        // matching the main-loop and AggregatePeopleFromItem contracts.
        var user = CreateTestUser("alice");
        _mockUserManager.Setup(m => m.GetUserById(user.Id)).Returns(user);
        var series = new Series { Id = Guid.NewGuid(), Name = "Fav Show" };
        _mockLibraryManager
            .SetupSequence(m => m.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem>())
            .Returns(new List<BaseItem> { series });
        _mockUserDataManager.Setup(m => m.GetUserData(user, series))
            .Returns(new UserItemData { Key = "k", Played = false, IsFavorite = true });
        _mockLibraryManager.Setup(m => m.GetPeople(series))
            .Throws(new OperationCanceledException());

        Assert.Throws<OperationCanceledException>(() => _service.GetUserWatchProfile(user.Id));
    }

    [Fact]
    public void BuildProfile_SeriesLevelAggregationGetPeopleCancelled_Propagates()
    {
        // A played episode whose parent series is present but NOT favorited reaches
        // AggregatePeopleFromItem(series); a cancellation there must propagate too.
        var user = CreateTestUser("alice");
        _mockUserManager.Setup(m => m.GetUserById(user.Id)).Returns(user);
        var seriesId = Guid.NewGuid();
        var series = new Series { Id = seriesId, Name = "Show" };
        var episode = new Episode
        {
            Id = Guid.NewGuid(),
            Name = "Pilot",
            SeriesId = seriesId,
            RunTimeTicks = TimeSpan.FromMinutes(45).Ticks
        };
        _mockLibraryManager
            .SetupSequence(m => m.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns(new List<BaseItem> { episode })
            .Returns(new List<BaseItem> { series });
        _mockUserDataManager.Setup(m => m.GetUserData(user, It.IsAny<BaseItem>()))
            .Returns(new UserItemData { Key = "k", Played = true, PlayCount = 1, IsFavorite = false });
        _mockLibraryManager.Setup(m => m.GetPeople(series))
            .Throws(new OperationCanceledException());

        Assert.Throws<OperationCanceledException>(() => _service.GetUserWatchProfile(user.Id));
        _mockLibraryManager.Verify(m => m.GetPeople(series), Times.Once);
    }

    private static User CreateTestUser(string username)
    {
        return new User(username, "default", "default") { Id = Guid.NewGuid() };
    }

    private static User CreateDisabledTestUser(string username)
    {
        var user = CreateTestUser(username);
        user.SetPermission(Jellyfin.Database.Implementations.Enums.PermissionKind.IsDisabled, true);
        return user;
    }

    [Fact]
    public void GetUserWatchProfile_DisabledUser_ReturnsNull()
    {
        var user = CreateDisabledTestUser("disabled");
        _mockUserManager.Setup(m => m.GetUserById(user.Id)).Returns(user);

        Assert.Null(_service.GetUserWatchProfile(user.Id));
    }

    [Fact]
    public void GetAllUserWatchProfiles_SkipsDisabledUsers()
    {
        var alice = CreateTestUser("alice");
        var bob = CreateDisabledTestUser("bob-disabled");
        _mockUserManager.Setup(m => m.GetUsers()).Returns(new[] { alice, bob }.AsQueryable());
        _mockLibraryManager.Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(new List<BaseItem>());

        var result = _service.GetAllUserWatchProfiles();

        Assert.Single(result);
        Assert.Contains(result, p => p.UserName == "alice");
        Assert.DoesNotContain(result, p => p.UserName == "bob-disabled");
    }

    [Fact]
    public void GetAllUserIds_ExcludesDisabledUsers()
    {
        var alice = CreateTestUser("alice");
        var bob = CreateDisabledTestUser("bob-disabled");
        _mockUserManager.Setup(m => m.GetUsers()).Returns(new[] { alice, bob }.AsQueryable());

        var ids = _service.GetAllUserIds();

        Assert.Single(ids);
        Assert.Contains(alice.Id, ids);
        Assert.DoesNotContain(bob.Id, ids);
    }

    [Fact]
    public void GetAllUserWatchProfiles_UnavailableRosterCannotEraseCachedRecommendations()
    {
        // A confirmed empty roster and an unavailable roster must remain distinct.
        _mockUserManager.Setup(m => m.GetUsers()).Returns((IEnumerable<Jellyfin.Database.Implementations.Entities.User>)null!);
        _mockLibraryManager.Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>())).Returns(new List<BaseItem>());

        Assert.Throws<InvalidOperationException>(() => _service.GetAllUserWatchProfiles());
        _mockLibraryManager.Verify(manager => manager.GetItemList(It.IsAny<InternalItemsQuery>()), Times.Never);
    }

    [Fact]
    public void GetAllUserIds_UnavailableRosterCannotPretendThatEveryAccountWasDeleted()
    {
        // An unavailable roster must not authorize pruning every per-user model.
        _mockUserManager.Setup(m => m.GetUsers()).Returns((IEnumerable<Jellyfin.Database.Implementations.Entities.User>)null!);

        Assert.Throws<InvalidOperationException>(() => _service.GetAllUserIds());
    }
}
