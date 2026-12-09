using Jellyfin.Plugin.JellyfinHelper.Configuration;
using Jellyfin.Plugin.JellyfinHelper.ScheduledTasks;
using Jellyfin.Plugin.JellyfinHelper.Services.Cleanup;
using Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.ScheduledTasks;

public sealed class CleanupSafetyRegressionTests : CleanupTaskTestBase
{
    private readonly string _root = Path.Join(Path.GetTempPath(), "jfh-cleanup-safety-" + Guid.NewGuid().ToString("N"));
    private readonly Mock<IFileSystem> _files = TestMockFactory.CreateFileSystem();
    private readonly Mock<ILibraryManager> _libraries = TestMockFactory.CreateLibraryManager();

    public CleanupSafetyRegressionTests()
    {
        Directory.CreateDirectory(_root);
        Config.UseTrash = true;
        Config.EmptyMediaFolderTaskMode = TaskMode.Activate;
        Config.TrickplayTaskMode = TaskMode.Activate;
        Config.OrphanedSubtitleTaskMode = TaskMode.Activate;
        _libraries.Setup(x => x.GetVirtualFolders()).Returns([new VirtualFolderInfo { Locations = [_root] }]);
        _files.Setup(x => x.GetDirectories(It.IsAny<string>())).Returns([]);
        _files.Setup(x => x.GetFiles(It.IsAny<string>(), It.IsAny<bool>())).Returns([]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmptyFolderCancellationDuringFileEnumerationNeverStartsRemoval(bool dryRun)
    {
        Config.EmptyMediaFolderTaskMode = dryRun ? TaskMode.DryRun : TaskMode.Activate;
        var orphan = CreateDirectory("Orphan");
        _files.Setup(x => x.GetDirectories(_root)).Returns([Metadata(orphan, true)]);
        using var cancellation = new CancellationTokenSource();
        _files.Setup(x => x.GetFiles(orphan)).Returns(Enumerable.Range(0, 1).Select(_ =>
        {
            cancellation.Cancel();
            return Metadata(Path.Join(orphan, "orphan.srt"));
        }));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => EmptyTask().ExecuteAsync(new Progress<double>(), cancellation.Token));

        MockTrashService.Verify(x => x.MoveToTrashWithResult(It.IsAny<string>(), It.IsAny<string>(), It.IsAny<ILogger>(), It.IsAny<DateTime?>()), Times.Never);
        MockTrackingService.Verify(x => x.RecordCleanup(It.IsAny<long>(), It.IsAny<int>(), It.IsAny<ILogger>()), Times.Never);
        Assert.True(Directory.Exists(orphan));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task EmptyFolderDeferredEnumerationFailurePreservesAffectedFolderAndVisitsSibling(bool directories)
    {
        var bad = CreateDirectory("Bad");
        var good = CreateDirectory("Good");
        _files.Setup(x => x.GetDirectories(_root)).Returns([Metadata(bad, true), Metadata(good, true)]);
        _files.Setup(x => x.GetFiles(good)).Returns([Metadata(Path.Join(good, "orphan.srt"))]);
        var failure = Enumerable.Range(0, 1).Select<int, FileSystemMetadata>(_ => throw new IOException("deferred enumeration failure"));
        if (directories)
        {
            _files.Setup(x => x.GetFiles(bad)).Returns([Metadata(Path.Join(bad, "orphan.srt"))]);
            _files.Setup(x => x.GetDirectories(bad)).Returns(failure);
        }
        else
        {
            _files.Setup(x => x.GetFiles(bad)).Returns(failure);
        }
        MockTrashService.Setup(x => x.MoveToTrashWithResult(good, It.IsAny<string>(), It.IsAny<ILogger>(), It.IsAny<DateTime?>())).Returns((true, 8L));

        await EmptyTask().ExecuteAsync(new Progress<double>(), CancellationToken.None);

        MockTrashService.Verify(x => x.MoveToTrashWithResult(bad, It.IsAny<string>(), It.IsAny<ILogger>(), It.IsAny<DateTime?>()), Times.Never);
        MockTrashService.Verify(x => x.MoveToTrashWithResult(good, It.IsAny<string>(), It.IsAny<ILogger>(), It.IsAny<DateTime?>()), Times.Once);
        MockTrackingService.Verify(x => x.RecordCleanup(8L, 1, It.IsAny<ILogger>()), Times.Once);
        Assert.True(Directory.Exists(bad));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ConfirmedDirectoryMovesAreRecordedExactlyOnceWhenTheMoveSignalsCancellation(bool trickplay, bool trackingFails)
    {
        var orphan = CreateDirectory(trickplay ? "Orphan.trickplay" : "Orphan");
        _files.Setup(x => x.GetDirectories(_root)).Returns([Metadata(orphan, true)]);
        _files.Setup(x => x.GetFiles(orphan)).Returns([Metadata(Path.Join(orphan, "orphan.srt"))]);
        using var cancellation = new CancellationTokenSource();
        if (trackingFails)
        {
            MockTrackingService.Setup(x => x.RecordCleanup(8L, 1, It.IsAny<ILogger>())).Throws(new IOException("statistics unavailable"));
        }
        MockTrashService.Setup(x => x.MoveToTrashWithResult(orphan, It.IsAny<string>(), It.IsAny<ILogger>(), It.IsAny<DateTime?>()))
            .Returns((string _, string _, ILogger _, DateTime? _) =>
            {
                cancellation.Cancel();
                return (true, 8L);
            });
        BaseLibraryCleanupTask task = trickplay
            ? new CleanTrickplayTask(_libraries.Object, _files.Object, TestMockFactory.CreatePluginLogService(), TestMockFactory.CreateLogger<CleanTrickplayTask>().Object, MockConfigHelper.Object, MockTrackingService.Object, MockTrashService.Object)
            : EmptyTask();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.ExecuteAsync(new Progress<double>(), cancellation.Token));

        MockTrackingService.Verify(x => x.RecordCleanup(8L, 1, It.IsAny<ILogger>()), Times.Once);
    }

    [Fact]
    public async Task ARealZeroByteSubtitleMoveCountsOneItemWithZeroBytes()
    {
        var video = Path.Join(_root, "Movie.mkv");
        var orphan = Path.Join(_root, "Orphan.en.srt");
        await File.WriteAllTextAsync(video, "video", TestContext.Current.CancellationToken);
        await File.WriteAllTextAsync(orphan, string.Empty, TestContext.Current.CancellationToken);
        _files.Setup(x => x.GetFiles(_root)).Returns([Metadata(video), Metadata(orphan, length: 0)]);
        var task = SubtitleTask(new TrashService(TestMockFactory.CreatePluginLogService()));

        await task.ExecuteAsync(new Progress<double>(), CancellationToken.None);

        Assert.False(File.Exists(orphan));
        Assert.Single(Directory.GetFiles(Path.Join(_root, ".trash")));
        MockTrackingService.Verify(x => x.RecordCleanup(0L, 1, It.IsAny<ILogger>()), Times.Once);
    }

    [Fact]
    public async Task ConfirmedSubtitleMoveIsRecordedOnCancellationWithoutStartingTheNextMove()
    {
        var video = Path.Join(_root, "Movie.mkv");
        var first = Path.Join(_root, "First.en.srt");
        var second = Path.Join(_root, "Second.en.srt");
        _files.Setup(x => x.GetFiles(_root)).Returns([Metadata(video), Metadata(first), Metadata(second)]);
        using var cancellation = new CancellationTokenSource();
        MockTrashService.Setup(x => x.MoveFileToTrashWithResult(first, It.IsAny<string>(), It.IsAny<ILogger>(), It.IsAny<DateTime?>()))
            .Returns((string _, string _, ILogger _, DateTime? _) =>
            {
                cancellation.Cancel();
                return (true, 8L);
            });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => SubtitleTask(MockTrashService.Object).ExecuteAsync(new Progress<double>(), cancellation.Token));

        MockTrackingService.Verify(x => x.RecordCleanup(8L, 1, It.IsAny<ILogger>()), Times.Once);
        MockTrashService.Verify(x => x.MoveFileToTrashWithResult(second, It.IsAny<string>(), It.IsAny<ILogger>(), It.IsAny<DateTime?>()), Times.Never);
    }

    [Fact]
    public async Task ASubtitleAlreadyMissingFromDiskDoesNotIncreaseLifetimeCounters()
    {
        Config.UseTrash = false;
        var video = Path.Join(_root, "Movie.mkv");
        await File.WriteAllTextAsync(video, "video", TestContext.Current.CancellationToken);
        _files.Setup(x => x.GetFiles(_root)).Returns([Metadata(video), Metadata(Path.Join(_root, "Missing.en.srt"))]);

        await SubtitleTask(MockTrashService.Object).ExecuteAsync(new Progress<double>(), CancellationToken.None);

        MockTrackingService.Verify(x => x.RecordCleanup(It.IsAny<long>(), It.IsAny<int>(), It.IsAny<ILogger>()), Times.Never);
    }

    [Theory]
    [InlineData(TaskMode.Activate)]
    [InlineData(TaskMode.DryRun)]
    public async Task LegacyCleanupOverridesRemainTrackedOnceAndLargeRunTotalsDoNotOverflow(TaskMode mode)
    {
        _libraries.Setup(x => x.GetVirtualFolders()).Returns([new VirtualFolderInfo { Locations = [_root, CreateDirectory("Second")] }]);
        var task = new LegacyCleanupTask(this, mode);

        await task.ExecuteAsync(new Progress<double>(), TestContext.Current.CancellationToken);

        Assert.Equal(2, task.LocationsProcessed);
        MockTrackingService.Verify(x => x.RecordCleanup(long.MaxValue, int.MaxValue, It.IsAny<ILogger>()), mode == TaskMode.Activate ? Times.Once() : Times.Never());
    }

    private sealed class LegacyCleanupTask(CleanupSafetyRegressionTests owner, TaskMode mode)
        : BaseLibraryCleanupTask(owner._libraries.Object, owner._files.Object, TestMockFactory.CreatePluginLogService(), TestMockFactory.CreateLogger().Object, owner.MockConfigHelper.Object, owner.MockTrackingService.Object, owner.MockTrashService.Object)
    {
        public int LocationsProcessed { get; private set; }
        protected override string TaskName => "LegacyCleanup";
        protected override string ItemLabel => "items";
        protected override TaskMode GetTaskMode() => mode;
        public void ProcessWithoutTotals() => ProcessLocationWithTracking(owner._root, false, null!, CancellationToken.None);
        protected override (int Deleted, long BytesFreed) ProcessLocation(string libraryPath, bool dryRun, CancellationToken cancellationToken)
        {
            LocationsProcessed++;
            return (int.MaxValue, long.MaxValue);
        }
    }

    [Fact]
    public void MissingTrackingTotalsAreRejectedBeforeLegacyCleanupStarts()
    {
        var task = new LegacyCleanupTask(this, TaskMode.Activate);

        var exception = Assert.Throws<ArgumentNullException>(task.ProcessWithoutTotals);

        Assert.Equal("totals", exception.ParamName);
        Assert.Equal(0, task.LocationsProcessed);
    }

    public override void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
        base.Dispose();
    }

    private static FileSystemMetadata Metadata(string path, bool directory = false, long length = 8) => new()
    {
        FullName = path, Name = Path.GetFileName(path), IsDirectory = directory, Length = length,
    };

    private string CreateDirectory(string name)
    {
        var path = Path.Join(_root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private CleanEmptyMediaFoldersTask EmptyTask() => new(_libraries.Object, _files.Object, TestMockFactory.CreatePluginLogService(), TestMockFactory.CreateLogger<CleanEmptyMediaFoldersTask>().Object, MockConfigHelper.Object, MockTrackingService.Object, MockTrashService.Object);

    private CleanOrphanedSubtitlesTask SubtitleTask(ITrashService trash) => new(_libraries.Object, _files.Object, TestMockFactory.CreatePluginLogService(), TestMockFactory.CreateLogger<CleanOrphanedSubtitlesTask>().Object, MockConfigHelper.Object, MockTrackingService.Object, trash);
}
