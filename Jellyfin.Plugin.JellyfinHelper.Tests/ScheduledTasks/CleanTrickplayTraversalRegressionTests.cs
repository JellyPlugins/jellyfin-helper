using System.Text.Json;
using Jellyfin.Plugin.JellyfinHelper.Api;
using Jellyfin.Plugin.JellyfinHelper.Configuration;
using Jellyfin.Plugin.JellyfinHelper.ScheduledTasks;
using Jellyfin.Plugin.JellyfinHelper.Services;
using Jellyfin.Plugin.JellyfinHelper.Services.Cleanup;
using Jellyfin.Plugin.JellyfinHelper.Services.ConfigAccess;
using Jellyfin.Plugin.JellyfinHelper.Services.PluginLog;
using Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.AspNetCore.Mvc;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.ScheduledTasks;

public sealed class CleanTrickplayTraversalRegressionTests : CleanupTaskTestBase
{
    private const int InitialItems = 7;
    private const long InitialBytes = 1234;
    private static readonly DateTime InitialTimestamp = new(2020, 1, 1, 0, 0, 0, DateTimeKind.Utc);
    private readonly string _libraryPath = Path.Join(Path.GetTempPath(), "jf-trickplay-regression-" + Guid.NewGuid().ToString("N"));
    private readonly Mock<IFileSystem> _fileSystem = TestMockFactory.CreateFileSystem();
    private readonly Mock<ILibraryManager> _libraryManager = TestMockFactory.CreateLibraryManager();
    private readonly Mock<ILogger<CleanTrickplayTask>> _logger = TestMockFactory.CreateLogger<CleanTrickplayTask>();
    private readonly Mock<IPluginConfigurationService> _configService;
    private readonly PluginLogService _pluginLog;
    private readonly CleanupTrackingService _trackingService;

    public CleanTrickplayTraversalRegressionTests()
    {
        Directory.CreateDirectory(_libraryPath);
        Config.TrickplayTaskMode = TaskMode.Activate;
        Config.PluginLogLevel = "DEBUG";
        Config.TotalItemsDeleted = InitialItems;
        Config.TotalBytesFreed = InitialBytes;
        Config.LastCleanupTimestamp = InitialTimestamp;
        _configService = TestMockFactory.CreateConfigurationService(Config);
        _pluginLog = new PluginLogService(_configService.Object);
        _trackingService = new CleanupTrackingService(_configService.Object, _pluginLog);
        _libraryManager.Setup(x => x.GetVirtualFolders())
            .Returns([new VirtualFolderInfo { Locations = [_libraryPath] }]);
        _fileSystem.Setup(x => x.GetDirectories(It.IsAny<string>()))
            .Returns((string path, bool _) => Directory.EnumerateDirectories(path).Select(DirectoryMetadata));
        _fileSystem.Setup(x => x.GetFiles(It.IsAny<string>(), It.IsAny<bool>()))
            .Returns((string path, bool _) => Directory.EnumerateFiles(path).Select(file => new FileSystemMetadata
            {
                FullName = file,
                Name = Path.GetFileName(file),
            }));
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(false, 37)]
    [InlineData(true, 0)]
    [InlineData(true, 37)]
    public async Task ExecuteAsync_RemovedOrphans_NoFollowUpWarningsAndExactOverviewCounters(bool useTrash, int payloadBytes)
    {
        Config.UseTrash = useTrash;
        var first = CreateTrickplay("First", payloadBytes);
        var second = CreateTrickplay("Second", payloadBytes);
        var valid = CreateTrickplay("Keep", 11);
        await File.WriteAllTextAsync(Path.Join(_libraryPath, "Keep", "Keep.mkv"), "video", TestContext.Current.CancellationToken);
        var task = CreateTask();

        await task.ExecuteAsync(new Progress<double>(), CancellationToken.None);

        Assert.False(Directory.Exists(first));
        Assert.False(Directory.Exists(second));
        Assert.True(Directory.Exists(valid));
        AssertOverviewCounters(InitialItems + 2, InitialBytes + (2L * payloadBytes));
        Assert.Empty(_pluginLog.GetEntries("WARN", "TrickplayCleaner"));
        Assert.Contains(_pluginLog.GetEntries("DEBUG", "TrickplayCleaner"), entry =>
            entry.Level == "DEBUG" && entry.Message.Contains(first, StringComparison.Ordinal)
            && entry.Message.Contains("Directory disappeared before child enumeration", StringComparison.Ordinal));
        var timestamp = Config.LastCleanupTimestamp;
        Assert.True(timestamp > InitialTimestamp);

        if (useTrash)
        {
            Assert.Equal(2, Directory.GetDirectories(TrashPath).Length);
            Assert.Equal(2L * payloadBytes, FileSystemHelper.CalculateDirectorySize(TrashPath));
        }
        else
        {
            Assert.False(Directory.Exists(TrashPath));
        }

        await task.ExecuteAsync(new Progress<double>(), CancellationToken.None);

        AssertOverviewCounters(InitialItems + 2, InitialBytes + (2L * payloadBytes));
        Assert.Equal(timestamp, Config.LastCleanupTimestamp);
        Assert.Empty(_pluginLog.GetEntries("WARN", "TrickplayCleaner"));
        _configService.Verify(x => x.ReadAndMutate(It.IsAny<Action<PluginConfiguration>>()), Times.Once);
        if (useTrash)
        {
            Assert.Equal(2, Directory.GetDirectories(TrashPath).Length);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExecuteAsync_DryRun_DoesNotRemoveOrMoveAndKeepsOverviewCounters(bool useTrash)
    {
        Config.UseTrash = useTrash;
        Config.TrickplayTaskMode = TaskMode.DryRun;
        var orphan = CreateTrickplay("DryRun", 23);

        await CreateTask().ExecuteAsync(new Progress<double>(), CancellationToken.None);

        Assert.True(Directory.Exists(orphan));
        Assert.False(Directory.Exists(TrashPath));
        AssertOverviewCounters(InitialItems, InitialBytes);
        Assert.Equal(InitialTimestamp, Config.LastCleanupTimestamp);
        Assert.Empty(_pluginLog.GetEntries("WARN", "TrickplayCleaner"));
        _fileSystem.Verify(x => x.GetDirectories(orphan), Times.Once);
        _configService.Verify(x => x.ReadAndMutate(It.IsAny<Action<PluginConfiguration>>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_FailedTrashMove_LogsFailureKeepsSourceAndOverviewCounters()
    {
        Config.UseTrash = true;
        var orphan = CreateTrickplay("FailedMove", 19);
        var blockedTrash = Path.Join(_libraryPath, "blocked-trash");
        await File.WriteAllTextAsync(blockedTrash, "not a directory", TestContext.Current.CancellationToken);
        MockConfigHelper.Setup(x => x.GetTrashPath(_libraryPath)).Returns(blockedTrash);

        await CreateTask().ExecuteAsync(new Progress<double>(), CancellationToken.None);

        Assert.True(Directory.Exists(orphan));
        AssertOverviewCounters(InitialItems, InitialBytes);
        Assert.Equal(InitialTimestamp, Config.LastCleanupTimestamp);
        Assert.Contains(_pluginLog.GetEntries("ERROR", "Trash"), entry =>
            entry.Message.Contains("Failed to move directory to trash", StringComparison.Ordinal));
        Assert.Empty(_pluginLog.GetEntries("WARN", "TrickplayCleaner"));
        _fileSystem.Verify(x => x.GetDirectories(orphan), Times.Once);
        _configService.Verify(x => x.ReadAndMutate(It.IsAny<Action<PluginConfiguration>>()), Times.Never);
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public async Task ExecuteAsync_ChildEnumerationFailure_IsolatedAndSiblingStillCounted(int failureKind, bool deferred)
    {
        var orphan = CreateTrickplay("Good", 17);
        var goodBranch = Path.Join(_libraryPath, "Good");
        var badBranch = Path.Join(_libraryPath, "BadBranch");
        Directory.CreateDirectory(badBranch);
        // The stack visits the failing branch first, so a swallowed library-wide abort cannot pass.
        _fileSystem.Setup(x => x.GetDirectories(_libraryPath))
            .Returns([DirectoryMetadata(goodBranch), DirectoryMetadata(badBranch)]);
        SetupEnumerationFailure(badBranch, EnumerationFailure(failureKind), deferred);

        await CreateTask().ExecuteAsync(new Progress<double>(), CancellationToken.None);

        Assert.False(Directory.Exists(orphan));
        AssertOverviewCounters(InitialItems + 1, InitialBytes + 17);
        Assert.Empty(_pluginLog.GetEntries("ERROR", "TrickplayCleaner"));
        if (failureKind == 0)
        {
            Assert.Empty(_pluginLog.GetEntries("WARN", "TrickplayCleaner"));
            Assert.Contains(_pluginLog.GetEntries("DEBUG", "TrickplayCleaner"), entry =>
                entry.Level == "DEBUG" && entry.Message.Contains(badBranch, StringComparison.Ordinal));
        }
        else
        {
            Assert.Contains(_pluginLog.GetEntries("WARN", "TrickplayCleaner"), entry =>
                entry.Message.Contains("Could not enumerate subdirectories of: " + badBranch, StringComparison.Ordinal));
        }
    }

    [Theory]
    [InlineData(0, false)]
    [InlineData(0, true)]
    [InlineData(1, false)]
    [InlineData(1, true)]
    [InlineData(2, false)]
    [InlineData(2, true)]
    public async Task ExecuteAsync_RootEnumerationFailure_RemainsVisibleAndOverviewCountersUnchanged(int failureKind, bool deferred)
    {
        SetupEnumerationFailure(_libraryPath, EnumerationFailure(failureKind), deferred);

        await CreateTask().ExecuteAsync(new Progress<double>(), CancellationToken.None);

        Assert.Contains(_pluginLog.GetEntries("WARN", "TrickplayCleaner"), entry =>
            entry.Message.Contains("Could not enumerate subdirectories of: " + _libraryPath, StringComparison.Ordinal));
        Assert.Empty(_pluginLog.GetEntries("ERROR", "TrickplayCleaner"));
        AssertOverviewCounters(InitialItems, InitialBytes);
        Assert.Equal(InitialTimestamp, Config.LastCleanupTimestamp);
        _configService.Verify(x => x.ReadAndMutate(It.IsAny<Action<PluginConfiguration>>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_UnexpectedChildEnumerationFailure_RemainsAnError()
    {
        var branch = Path.Join(_libraryPath, "UnexpectedFailure");
        Directory.CreateDirectory(branch);
        SetupEnumerationFailure(branch, new InvalidOperationException("unexpected scan failure"), true);

        await CreateTask().ExecuteAsync(new Progress<double>(), CancellationToken.None);

        Assert.Contains(_pluginLog.GetEntries("ERROR", "TrickplayCleaner"), entry =>
            entry.Message.Contains("Error scanning directory", StringComparison.Ordinal));
        AssertOverviewCounters(InitialItems, InitialBytes);
        _configService.Verify(x => x.ReadAndMutate(It.IsAny<Action<PluginConfiguration>>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_CancellationDuringChildEnumeration_PropagatesWithoutRecordingCleanup()
    {
        var branch = Path.Join(_libraryPath, "CancelledBranch");
        Directory.CreateDirectory(branch);
        using var cancellation = new CancellationTokenSource();
        _fileSystem.Setup(x => x.GetDirectories(branch))
            .Returns(Enumerable.Range(0, 2).Select(_ =>
            {
                cancellation.Cancel();
                return DirectoryMetadata(Path.Join(branch, "Child"));
            }));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            CreateTask().ExecuteAsync(new Progress<double>(), cancellation.Token));

        AssertOverviewCounters(InitialItems, InitialBytes);
        Assert.Empty(_pluginLog.GetEntries("WARN", "TrickplayCleaner"));
        _configService.Verify(x => x.ReadAndMutate(It.IsAny<Action<PluginConfiguration>>()), Times.Never);
    }

    [Fact]
    public async Task ExecuteAsync_NestedTrickplayInsideValidTrickplay_RemainsSkipped()
    {
        var valid = CreateTrickplay("KeepNested", 13);
        await File.WriteAllTextAsync(Path.Join(_libraryPath, "KeepNested", "KeepNested.mkv"), "video", TestContext.Current.CancellationToken);
        var nested = Path.Join(valid, "Nested.trickplay");
        Directory.CreateDirectory(nested);

        await CreateTask().ExecuteAsync(new Progress<double>(), CancellationToken.None);

        Assert.True(Directory.Exists(valid));
        Assert.True(Directory.Exists(nested));
        AssertOverviewCounters(InitialItems, InitialBytes);
        Assert.Empty(_pluginLog.GetEntries("WARN", "TrickplayCleaner"));
        _fileSystem.Verify(x => x.GetDirectories(nested), Times.Once);
    }

    public override void Dispose()
    {
        if (Directory.Exists(_libraryPath))
        {
            Directory.Delete(_libraryPath, true);
        }

        base.Dispose();
    }

    private string TrashPath => Path.Join(_libraryPath, ".trash");

    private static FileSystemMetadata DirectoryMetadata(string path) => new()
    {
        FullName = path,
        Name = Path.GetFileName(path),
        IsDirectory = true,
    };

    private static Exception EnumerationFailure(int kind) => kind switch
    {
        0 => new DirectoryNotFoundException("directory disappeared"),
        1 => new IOException("directory read failed"),
        2 => new UnauthorizedAccessException("directory access denied"),
        _ => throw new ArgumentOutOfRangeException(nameof(kind)),
    };

    private static IEnumerable<FileSystemMetadata> FailDuringEnumeration(Exception exception) =>
        Enumerable.Range(0, 1).Select<int, FileSystemMetadata>(_ => throw exception);

    private CleanTrickplayTask CreateTask() => new(
        _libraryManager.Object,
        _fileSystem.Object,
        _pluginLog,
        _logger.Object,
        MockConfigHelper.Object,
        _trackingService,
        new TrashService(_pluginLog));

    private string CreateTrickplay(string name, int payloadBytes)
    {
        var path = Path.Join(_libraryPath, name, name + ".trickplay");
        Directory.CreateDirectory(path);
        if (payloadBytes > 0)
        {
            var thumbnails = Path.Join(path, "320");
            Directory.CreateDirectory(thumbnails);
            File.WriteAllBytes(Path.Join(thumbnails, "00001.jpg"), new byte[payloadBytes]);
        }

        return path;
    }

    private void SetupEnumerationFailure(string path, Exception exception, bool deferred)
    {
        var setup = _fileSystem.Setup(x => x.GetDirectories(path));
        if (deferred)
        {
            setup.Returns(FailDuringEnumeration(exception));
        }
        else
        {
            setup.Throws(exception);
        }
    }

    private void AssertOverviewCounters(int expectedItems, long expectedBytes)
    {
        var controller = new CleanupStatisticsController(_trackingService);
        var response = Assert.IsType<OkObjectResult>(controller.GetCleanupStatistics());
        var json = JsonSerializer.SerializeToElement(response.Value);
        Assert.Equal(expectedItems, json.GetProperty("TotalItemsDeleted").GetInt32());
        Assert.Equal(expectedBytes, json.GetProperty("TotalBytesFreed").GetInt64());
        Assert.Equal(Config.LastCleanupTimestamp, json.GetProperty("LastCleanupTimestamp").GetDateTime());
    }
}
