using Jellyfin.Data.Enums;
using Jellyfin.Plugin.JellyfinHelper.Configuration;
using Jellyfin.Plugin.JellyfinHelper.Services;
using Jellyfin.Plugin.JellyfinHelper.Services.Cleanup;
using Jellyfin.Plugin.JellyfinHelper.Services.Statistics;
using Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Statistics;

public class MediaStatisticsServiceTests
{
    private readonly Mock<ILibraryManager> _libraryManagerMock;
    private readonly Mock<IFileSystem> _fileSystemMock;
    private readonly MediaStatisticsService _service;

    public MediaStatisticsServiceTests()
    {
        _libraryManagerMock = TestMockFactory.CreateLibraryManager();
        _libraryManagerMock.Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>())).Returns([]);
        _fileSystemMock = TestMockFactory.CreateFileSystem();
        var loggerMock = TestMockFactory.CreateLogger<MediaStatisticsService>();
        var configHelperMock = TestMockFactory.CreateCleanupConfigHelper();
        _service = new MediaStatisticsService(_libraryManagerMock.Object, _fileSystemMock.Object, TestMockFactory.CreatePluginLogService(), loggerMock.Object, configHelperMock.Object);
    }

    private static string TestPath(params string[] segments)
        => Path.DirectorySeparatorChar + string.Join(Path.DirectorySeparatorChar, segments);

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TaskStatisticsReportsCompletedLibrariesAndIgnoresObserverFailures(bool observerFails)
    {
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([
            new VirtualFolderInfo { Name = "First", Locations = [] },
            new VirtualFolderInfo { Name = "Second", Locations = [] }
        ]);
        var values = new List<double>();
        var result = await _service.CalculateStatisticsForTaskAsync(new InlineProgress(value =>
        {
            values.Add(value);
            if (observerFails) throw new IOException("observer unavailable");
        }), TestContext.Current.CancellationToken);
        Assert.Equal(2, result.Libraries.Count);
        Assert.Equal([5, 50, 95], values);
    }

    private sealed class InlineProgress(Action<double> action) : IProgress<double>
    {
        public void Report(double value) => action(value);
    }

    private MediaStatisticsService CreateServiceWithInternalPath(string? internalPath)
    {
        var loggerMock = TestMockFactory.CreateLogger<MediaStatisticsService>();
        var configHelperMock = TestMockFactory.CreateCleanupConfigHelper();
        configHelperMock.Setup(c => c.GetInternalTrickplayPath()).Returns(internalPath);
        return new MediaStatisticsService(
            _libraryManagerMock.Object,
            _fileSystemMock.Object,
            TestMockFactory.CreatePluginLogService(),
            loggerMock.Object,
            configHelperMock.Object);
    }

    [Fact]
    public void CalculateStatistics_NoLibraries_ReturnsEmptyResult()
    {
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([]);

        var result = _service.CalculateStatistics();

        Assert.Empty(result.Libraries);
        Assert.Empty(result.Movies);
        Assert.Empty(result.TvShows);
        Assert.Empty(result.Music);
        Assert.Empty(result.Other);
        Assert.Equal(0, result.TotalMovieVideoSize);
        Assert.Equal(0, result.TotalTvShowVideoSize);
        Assert.Equal(0, result.TotalTrickplaySize);
        Assert.Equal(0, result.InternalTrickplaySize);
    }

    [Fact]
    public void CalculateStatistics_MovieLibrary_ClassifiesVideoFiles()
    {
        var libraryPath = TestPath("media", "movies");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var mkvFile = new FileSystemMetadata
        {
            FullName = TestPath("media", "movies", "Film.mkv"),
            Name = "Film.mkv",
            Length = 1_500_000_000,
            IsDirectory = false
        };

        var mp4File = new FileSystemMetadata
        {
            FullName = TestPath("media", "movies", "Film2.mp4"),
            Name = "Film2.mp4",
            Length = 2_000_000_000,
            IsDirectory = false
        };

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns([mkvFile, mp4File]);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        var result = _service.CalculateStatistics();

        var library = Assert.Single(result.Libraries);
        Assert.Single(result.Movies);
        Assert.Empty(result.TvShows);
        Assert.Equal(3_500_000_000, result.TotalMovieVideoSize);
        Assert.Equal(2, library.VideoFileCount);
    }

    [Fact]
    [Trait("Category", "Performance")]
    public void CalculateStatistics_10000Files_CompletesWithin3Seconds()
    {
        var libraryPath = TestPath("media", "movies");
        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var files = new List<FileSystemMetadata>(10_000);
        for (var i = 0; i < 10_000; i++)
        {
            files.Add(new FileSystemMetadata
            {
                FullName = TestPath("media", "movies", $"Film{i:D5}.mkv"),
                Name = $"Film{i:D5}.mkv",
                Length = 1_000_000_000,
                IsDirectory = false
            });
        }

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns(files);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        var sw = System.Diagnostics.Stopwatch.StartNew();
        var result = _service.CalculateStatistics();
        sw.Stop();

        var resultLibrary = Assert.Single(result.Libraries);
        Assert.Equal(10_000, resultLibrary.VideoFileCount);
        if (Environment.GetEnvironmentVariable("RUN_PERF_ASSERTS") == "1")
        {
            Assert.True(sw.ElapsedMilliseconds < 3000, "Scan took too long: " + sw.ElapsedMilliseconds + "ms");
        }
    }

    [Fact]
    public void CalculateStatistics_TvShowLibrary_ClassifiesCorrectly()
    {
        var libraryPath = TestPath("media", "tv");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "TV Shows",
            CollectionType = CollectionTypeOptions.tvshows,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var videoFile = new FileSystemMetadata
        {
            FullName = TestPath("media", "tv", "Episode.mkv"),
            Name = "Episode.mkv",
            Length = 500_000_000,
            IsDirectory = false
        };

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns([videoFile]);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        var result = _service.CalculateStatistics();

        Assert.Single(result.TvShows);
        Assert.Empty(result.Movies);
        Assert.Equal(500_000_000, result.TotalTvShowVideoSize);
    }

    [Fact]
    public void CalculateStatistics_MusicLibrary_ClassifiesAudioFiles()
    {
        var libraryPath = TestPath("media", "music");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Music",
            CollectionType = CollectionTypeOptions.music,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var flacFile = new FileSystemMetadata
        {
            FullName = TestPath("media", "music", "Song.flac"),
            Name = "Song.flac",
            Length = 30_000_000,
            IsDirectory = false
        };

        var mp3File = new FileSystemMetadata
        {
            FullName = TestPath("media", "music", "Track.mp3"),
            Name = "Track.mp3",
            Length = 5_000_000,
            IsDirectory = false
        };

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns([flacFile, mp3File]);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        var result = _service.CalculateStatistics();

        Assert.Single(result.Music);
        Assert.Equal(35_000_000, result.TotalMusicAudioSize);
        Assert.Equal(2, result.Libraries[0].AudioFileCount);
    }

    [Fact]
    public void CalculateStatistics_SubtitleFiles_CountedCorrectly()
    {
        var libraryPath = TestPath("media", "movies");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var srtFile = new FileSystemMetadata
        {
            FullName = TestPath("media", "movies", "Film.srt"),
            Name = "Film.srt",
            Length = 50_000,
            IsDirectory = false
        };

        var assFile = new FileSystemMetadata
        {
            FullName = TestPath("media", "movies", "Film.ass"),
            Name = "Film.ass",
            Length = 80_000,
            IsDirectory = false
        };

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns([srtFile, assFile]);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        var result = _service.CalculateStatistics();

        Assert.Equal(130_000, result.TotalSubtitleSize);
        Assert.Equal(2, result.Libraries[0].SubtitleFileCount);
    }

    [Fact]
    public void CalculateStatistics_ImageFiles_CountedCorrectly()
    {
        var libraryPath = TestPath("media", "movies");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var jpgFile = new FileSystemMetadata
        {
            FullName = TestPath("media", "movies", "poster.jpg"),
            Name = "poster.jpg",
            Length = 200_000,
            IsDirectory = false
        };

        var pngFile = new FileSystemMetadata
        {
            FullName = TestPath("media", "movies", "backdrop.png"),
            Name = "backdrop.png",
            Length = 500_000,
            IsDirectory = false
        };

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns([jpgFile, pngFile]);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        var result = _service.CalculateStatistics();

        Assert.Equal(700_000, result.TotalImageSize);
        Assert.Equal(2, result.Libraries[0].ImageFileCount);
    }

    [Fact]
    public void CalculateStatistics_NfoFiles_CountedCorrectly()
    {
        var libraryPath = TestPath("media", "movies");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var nfoFile = new FileSystemMetadata
        {
            FullName = TestPath("media", "movies", "Film.nfo"),
            Name = "Film.nfo",
            Length = 10_000,
            IsDirectory = false
        };

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns([nfoFile]);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        var result = _service.CalculateStatistics();

        Assert.Equal(10_000, result.TotalNfoSize);
        Assert.Equal(1, result.Libraries[0].NfoFileCount);
    }

    [Fact]
    public void CalculateStatistics_TrickplayFolder_SizeCalculated()
    {
        var libraryPath = TestPath("media", "movies");
        var trickplayPath = TestPath("media", "movies", "Film.trickplay");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns([]);

        var trickplayDir = new FileSystemMetadata
        {
            FullName = trickplayPath,
            Name = "Film.trickplay",
            IsDirectory = true
        };
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([trickplayDir]);

        // Trickplay folder content
        var trickplayFile1 = new FileSystemMetadata
        {
            FullName = TestPath("media", "movies", "Film.trickplay", "001.jpg"),
            Name = "001.jpg",
            Length = 25_000,
            IsDirectory = false
        };
        var trickplayFile2 = new FileSystemMetadata
        {
            FullName = TestPath("media", "movies", "Film.trickplay", "002.jpg"),
            Name = "002.jpg",
            Length = 25_000,
            IsDirectory = false
        };
        _fileSystemMock.Setup(f => f.GetFiles(trickplayPath)).Returns([trickplayFile1, trickplayFile2]);
        _fileSystemMock.Setup(f => f.GetDirectories(trickplayPath)).Returns([]);

        var result = _service.CalculateStatistics();

        Assert.Equal(50_000, result.TotalTrickplaySize);
        Assert.Equal(1, result.Libraries[0].TrickplayFolderCount);
    }

    [Fact]
    public void CalculateStatistics_TrickplaySymlinkCycle_TerminatesAndCountsOnce()
    {
        // A link inside a .trickplay folder pointing back at it must terminate
        // instead of recursing until the stack overflows; files count once.
        var libraryPath = TestPath("media", "movies");
        var trickplayPath = TestPath("media", "movies", "Film.trickplay");
        var linkPath = TestPath("media", "movies", "Film.trickplay", "loop");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns([]);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([
            new FileSystemMetadata { FullName = trickplayPath, Name = "Film.trickplay", IsDirectory = true }
        ]);

        var tile = new FileSystemMetadata
        {
            FullName = TestPath("media", "movies", "Film.trickplay", "001.jpg"),
            Name = "001.jpg",
            Length = 10_000,
            IsDirectory = false
        };
        _fileSystemMock.Setup(f => f.GetFiles(trickplayPath)).Returns([tile]);
        _fileSystemMock.Setup(f => f.GetDirectories(trickplayPath)).Returns([
            new FileSystemMetadata { FullName = linkPath, Name = "loop", IsDirectory = true }
        ]);
        _fileSystemMock.Setup(f => f.GetFiles(linkPath)).Returns([]);
        _fileSystemMock.Setup(f => f.GetDirectories(linkPath)).Returns([
            new FileSystemMetadata { FullName = trickplayPath, Name = "Film.trickplay", IsDirectory = true }
        ]);

        var result = _service.CalculateStatistics();

        Assert.Equal(10_000, result.TotalTrickplaySize);
        Assert.Equal(1, result.Libraries[0].TrickplayFolderCount);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("")]
    [InlineData("   ")]
    public void CalculateStatistics_InternalTrickplayPathUnset_ReturnsZero(string? internalPath)
    {
        // Without a server trickplay path there is no Jellyfin managed data to measure.
        var service = CreateServiceWithInternalPath(internalPath);
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([]);

        var result = service.CalculateStatistics();

        Assert.Equal(0, result.InternalTrickplaySize);
        Assert.Equal(0, result.TotalTrickplaySize);
    }

    [Fact]
    public void CalculateStatistics_InternalTrickplayPathMissing_ReturnsZero()
    {
        var internalPath = TestPath("config", "data", "trickplay");
        var service = CreateServiceWithInternalPath(internalPath);
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([]);
        _fileSystemMock.Setup(f => f.DirectoryExists(internalPath)).Returns(false);

        var result = service.CalculateStatistics();

        Assert.Equal(0, result.InternalTrickplaySize);
    }

    [Fact]
    public void CalculateStatistics_InternalTrickplay_SumsNestedFiles()
    {
        // Internal images are sharded per item id, so the walk must descend through nested resolution folders.
        var internalPath = TestPath("config", "data", "trickplay");
        var shardDir = TestPath("config", "data", "trickplay", "ab");
        var itemDir = TestPath("config", "data", "trickplay", "ab", "abcdef");
        var resolutionDir = TestPath("config", "data", "trickplay", "ab", "abcdef", "320 - 10x10");
        var service = CreateServiceWithInternalPath(internalPath);
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([]);
        _fileSystemMock.Setup(f => f.DirectoryExists(internalPath)).Returns(true);
        _fileSystemMock.Setup(f => f.GetFiles(internalPath)).Returns([]);
        _fileSystemMock.Setup(f => f.GetDirectories(internalPath)).Returns([
            new FileSystemMetadata { FullName = shardDir, Name = "ab", IsDirectory = true }
        ]);
        _fileSystemMock.Setup(f => f.GetFiles(shardDir)).Returns([]);
        _fileSystemMock.Setup(f => f.GetDirectories(shardDir)).Returns([
            new FileSystemMetadata { FullName = itemDir, Name = "abcdef", IsDirectory = true }
        ]);
        _fileSystemMock.Setup(f => f.GetFiles(itemDir)).Returns([]);
        _fileSystemMock.Setup(f => f.GetDirectories(itemDir)).Returns([
            new FileSystemMetadata { FullName = resolutionDir, Name = "320 - 10x10", IsDirectory = true }
        ]);
        _fileSystemMock.Setup(f => f.GetFiles(resolutionDir)).Returns([
            new FileSystemMetadata { FullName = TestPath("config", "data", "trickplay", "ab", "abcdef", "320 - 10x10", "0.jpg"), Name = "0.jpg", Length = 100_000, IsDirectory = false },
            new FileSystemMetadata { FullName = TestPath("config", "data", "trickplay", "ab", "abcdef", "320 - 10x10", "1.jpg"), Name = "1.jpg", Length = 50_000, IsDirectory = false }
        ]);
        _fileSystemMock.Setup(f => f.GetDirectories(resolutionDir)).Returns([]);

        var result = service.CalculateStatistics();

        Assert.Equal(150_000, result.InternalTrickplaySize);
        Assert.Empty(result.Libraries);
        Assert.Equal(0, result.TotalTrickplaySize);
    }

    // Exception kinds passed to the unreadable-subdirectory theory. An enum is serializable so the test explorer can
    // enumerate each row; the actual exception is built inside the test from this selector.
    public enum WalkErrorKind
    {
        Io,
        UnauthorizedAccess,
        Argument,
        NotSupported,
        TooLong,
    }

    private static Exception CreateWalkError(WalkErrorKind kind) => kind switch
    {
        WalkErrorKind.Io => new IOException("Denied"),
        WalkErrorKind.UnauthorizedAccess => new UnauthorizedAccessException("Denied"),
        WalkErrorKind.Argument => new ArgumentException("Invalid path"),
        WalkErrorKind.NotSupported => new NotSupportedException("Invalid path"),
        WalkErrorKind.TooLong => new PathTooLongException("Too long"),
        _ => new IOException("Denied"),
    };

    public static TheoryData<WalkErrorKind> UnreadableSubdirectoryErrors() => new()
    {
        WalkErrorKind.Io,
        WalkErrorKind.UnauthorizedAccess,
        WalkErrorKind.Argument,
        WalkErrorKind.NotSupported,
        WalkErrorKind.TooLong,
    };

    [Theory]
    [MemberData(nameof(UnreadableSubdirectoryErrors))]
    public void CalculateStatistics_InternalTrickplayUnreadableSubdir_KeepsPartialSum(WalkErrorKind kind)
    {
        // An unreadable descendant is skipped without discarding the bytes already counted (best-effort scan).
        var internalPath = TestPath("config", "data", "trickplay");
        var goodDir = TestPath("config", "data", "trickplay", "aa");
        var badDir = TestPath("config", "data", "trickplay", "bb");
        var service = CreateServiceWithInternalPath(internalPath);
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([]);
        _fileSystemMock.Setup(f => f.DirectoryExists(internalPath)).Returns(true);
        _fileSystemMock.Setup(f => f.GetFiles(internalPath)).Returns([]);
        _fileSystemMock.Setup(f => f.GetDirectories(internalPath)).Returns([
            new FileSystemMetadata { FullName = goodDir, Name = "aa", IsDirectory = true },
            new FileSystemMetadata { FullName = badDir, Name = "bb", IsDirectory = true }
        ]);
        _fileSystemMock.Setup(f => f.GetFiles(goodDir)).Returns([
            new FileSystemMetadata { FullName = TestPath("config", "data", "trickplay", "aa", "0.jpg"), Name = "0.jpg", Length = 40_000, IsDirectory = false }
        ]);
        _fileSystemMock.Setup(f => f.GetDirectories(goodDir)).Returns([]);
        _fileSystemMock.Setup(f => f.GetFiles(badDir)).Throws(CreateWalkError(kind));

        var result = service.CalculateStatistics();

        Assert.Equal(40_000, result.InternalTrickplaySize);
    }

    [Fact]
    public void CalculateStatistics_InternalTrickplayStatFailure_ReturnsZero()
    {
        // A path that cannot even be stat'ed fails the internal measurement, never the scan.
        var internalPath = TestPath("config", "data", "trickplay");
        var service = CreateServiceWithInternalPath(internalPath);
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([]);
        _fileSystemMock.Setup(f => f.DirectoryExists(internalPath)).Throws(new ArgumentException("Invalid path"));

        var result = service.CalculateStatistics();

        Assert.Equal(0, result.InternalTrickplaySize);
    }

    [Fact]
    public void CalculateStatistics_InternalAndAlongsideTrickplay_StaySeparate()
    {
        // Internal bytes must never leak into library totals or the alongside aggregate.
        var libraryPath = TestPath("media", "movies");
        var trickplayPath = TestPath("media", "movies", "Film.trickplay");
        var internalPath = TestPath("config", "data", "trickplay");
        var service = CreateServiceWithInternalPath(internalPath);
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([
            new VirtualFolderInfo
            {
                Name = "Movies",
                CollectionType = CollectionTypeOptions.movies,
                Locations = [libraryPath]
            }
        ]);
        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns([]);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([
            new FileSystemMetadata { FullName = trickplayPath, Name = "Film.trickplay", IsDirectory = true }
        ]);
        _fileSystemMock.Setup(f => f.GetFiles(trickplayPath)).Returns([
            new FileSystemMetadata { FullName = TestPath("media", "movies", "Film.trickplay", "001.jpg"), Name = "001.jpg", Length = 50_000, IsDirectory = false }
        ]);
        _fileSystemMock.Setup(f => f.GetDirectories(trickplayPath)).Returns([]);
        _fileSystemMock.Setup(f => f.DirectoryExists(internalPath)).Returns(true);
        _fileSystemMock.Setup(f => f.GetFiles(internalPath)).Returns([
            new FileSystemMetadata { FullName = TestPath("config", "data", "trickplay", "0.jpg"), Name = "0.jpg", Length = 30_000, IsDirectory = false }
        ]);
        _fileSystemMock.Setup(f => f.GetDirectories(internalPath)).Returns([]);

        var result = service.CalculateStatistics();

        Assert.Equal(50_000, result.TotalTrickplaySize);
        Assert.Equal(50_000, result.Libraries[0].TrickplaySize);
        Assert.Equal(50_000, result.Libraries[0].TotalSize);
        Assert.Equal(30_000, result.InternalTrickplaySize);
    }

    [Fact]
    public void CalculateStatistics_InternalTrickplayLink_Skipped_KeepsPartialSum()
    {
        // A linked shard is never descended into; the readable remainder still counts.
        var internalPath = TestPath("config", "data", "trickplay");
        var goodDir = TestPath("config", "data", "trickplay", "aa");
        var linkDir = TestPath("config", "data", "trickplay", "bb");
        var links = new HashSet<string>(StringComparer.Ordinal) { linkDir };
        var service = CreateLinkAwareService(internalPath, links.Contains);
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([]);
        _fileSystemMock.Setup(f => f.DirectoryExists(internalPath)).Returns(true);
        _fileSystemMock.Setup(f => f.GetFiles(internalPath)).Returns([]);
        _fileSystemMock.Setup(f => f.GetDirectories(internalPath)).Returns([
            new FileSystemMetadata { FullName = goodDir, Name = "aa", IsDirectory = true },
            new FileSystemMetadata { FullName = linkDir, Name = "bb", IsDirectory = true }
        ]);
        _fileSystemMock.Setup(f => f.GetFiles(goodDir)).Returns([
            new FileSystemMetadata { FullName = TestPath("config", "data", "trickplay", "aa", "0.jpg"), Name = "0.jpg", Length = 40_000, IsDirectory = false }
        ]);
        _fileSystemMock.Setup(f => f.GetDirectories(goodDir)).Returns([]);
        _fileSystemMock.Setup(f => f.GetFiles(linkDir)).Returns([
            new FileSystemMetadata { FullName = TestPath("config", "data", "trickplay", "bb", "0.jpg"), Name = "0.jpg", Length = 40_000, IsDirectory = false }
        ]);

        var result = service.CalculateStatistics();

        Assert.Equal(40_000, result.InternalTrickplaySize);
        _fileSystemMock.Verify(f => f.GetFiles(linkDir), Times.Never);
    }

    [Fact]
    public void CalculateStatistics_InternalTrickplayLinkToAncestor_CountsOnce()
    {
        // A link to an ancestor re-exposes the same files under a longer path; only the first visit counts.
        var internalPath = TestPath("config", "data", "trickplay");
        var linkDir = TestPath("config", "data", "trickplay", "link");
        var links = new HashSet<string>(StringComparer.Ordinal) { linkDir };
        var service = CreateLinkAwareService(internalPath, links.Contains);
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([]);
        _fileSystemMock.Setup(f => f.DirectoryExists(internalPath)).Returns(true);
        _fileSystemMock.Setup(f => f.GetFiles(internalPath)).Returns([
            new FileSystemMetadata { FullName = TestPath("config", "data", "trickplay", "0.jpg"), Name = "0.jpg", Length = 10_000, IsDirectory = false }
        ]);
        _fileSystemMock.Setup(f => f.GetDirectories(internalPath)).Returns([
            new FileSystemMetadata { FullName = linkDir, Name = "link", IsDirectory = true }
        ]);
        _fileSystemMock.Setup(f => f.GetFiles(linkDir)).Returns([
            new FileSystemMetadata { FullName = TestPath("config", "data", "trickplay", "link", "0.jpg"), Name = "0.jpg", Length = 10_000, IsDirectory = false }
        ]);
        _fileSystemMock.Setup(f => f.GetDirectories(linkDir)).Returns([
            new FileSystemMetadata { FullName = linkDir, Name = "link", IsDirectory = true }
        ]);

        var result = service.CalculateStatistics();

        Assert.Equal(10_000, result.InternalTrickplaySize);
        _fileSystemMock.Verify(f => f.GetFiles(linkDir), Times.Never);
    }

    [Fact]
    public void CalculateStatistics_InternalTrickplayFileLink_NotCounted()
    {
        // A linked file reports its target length, so it is skipped before adding: only stored bytes count.
        var internalPath = TestPath("config", "data", "trickplay");
        var tilePath = TestPath("config", "data", "trickplay", "0.jpg");
        var linkPath = TestPath("config", "data", "trickplay", "1.jpg");
        var links = new HashSet<string>(StringComparer.Ordinal) { linkPath };
        var service = CreateLinkAwareService(internalPath, links.Contains);
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([]);
        _fileSystemMock.Setup(f => f.DirectoryExists(internalPath)).Returns(true);
        _fileSystemMock.Setup(f => f.GetFiles(internalPath)).Returns([
            new FileSystemMetadata { FullName = tilePath, Name = "0.jpg", Length = 10_000, IsDirectory = false },
            new FileSystemMetadata { FullName = linkPath, Name = "1.jpg", Length = 1_000_000, IsDirectory = false }
        ]);
        _fileSystemMock.Setup(f => f.GetDirectories(internalPath)).Returns([]);

        var result = service.CalculateStatistics();

        Assert.Equal(10_000, result.InternalTrickplaySize);
    }

    [Fact]
    public void CalculateStatistics_AlongsideTrickplayLinkRoot_Skipped()
    {
        // A linked *.trickplay folder stores nothing here; neither its size nor its count joins the library.
        var libraryPath = TestPath("media", "movies");
        var linkPath = TestPath("media", "movies", "Film.trickplay");
        var links = new HashSet<string>(StringComparer.Ordinal) { linkPath };
        var service = CreateLinkAwareService(null, links.Contains);
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([
            new VirtualFolderInfo
            {
                Name = "Movies",
                CollectionType = CollectionTypeOptions.movies,
                Locations = [libraryPath]
            }
        ]);
        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns([]);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([
            new FileSystemMetadata { FullName = linkPath, Name = "Film.trickplay", IsDirectory = true }
        ]);
        _fileSystemMock.Setup(f => f.GetFiles(linkPath)).Returns([
            new FileSystemMetadata { FullName = TestPath("media", "movies", "Film.trickplay", "0.jpg"), Name = "0.jpg", Length = 99_000, IsDirectory = false }
        ]);

        var result = service.CalculateStatistics();

        Assert.Equal(0, result.TotalTrickplaySize);
        Assert.Equal(0, result.Libraries[0].TrickplayFolderCount);
        _fileSystemMock.Verify(f => f.GetFiles(linkPath), Times.Never);
    }

    [Fact]
    public void CalculateStatistics_InternalTrickplaySymlinkedRoot_StillMeasured()
    {
        // A relocated (symlinked) internal store still holds the data, so the root itself is never skipped.
        var internalPath = TestPath("config", "data", "trickplay");
        var links = new HashSet<string>(StringComparer.Ordinal) { internalPath };
        var service = CreateLinkAwareService(internalPath, links.Contains);
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([]);
        _fileSystemMock.Setup(f => f.DirectoryExists(internalPath)).Returns(true);
        _fileSystemMock.Setup(f => f.GetFiles(internalPath)).Returns([
            new FileSystemMetadata { FullName = TestPath("config", "data", "trickplay", "0.jpg"), Name = "0.jpg", Length = 25_000, IsDirectory = false }
        ]);
        _fileSystemMock.Setup(f => f.GetDirectories(internalPath)).Returns([]);

        var result = service.CalculateStatistics();

        Assert.Equal(25_000, result.InternalTrickplaySize);
    }

    [Fact]
    public void CalculateStatistics_InternalTrickplayLinkStatFailure_SkipsEntry()
    {
        // A directory entry that cannot be stat'ed is never descended into (fail closed).
        var internalPath = TestPath("config", "data", "trickplay");
        var goodDir = TestPath("config", "data", "trickplay", "aa");
        var service = CreateLinkAwareService(internalPath, path =>
        {
            if (path == goodDir)
            {
                throw new UnauthorizedAccessException("Denied");
            }

            return false;
        });
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([]);
        _fileSystemMock.Setup(f => f.DirectoryExists(internalPath)).Returns(true);
        _fileSystemMock.Setup(f => f.GetFiles(internalPath)).Returns([
            new FileSystemMetadata { FullName = TestPath("config", "data", "trickplay", "0.jpg"), Name = "0.jpg", Length = 5_000, IsDirectory = false }
        ]);
        _fileSystemMock.Setup(f => f.GetDirectories(internalPath)).Returns([
            new FileSystemMetadata { FullName = goodDir, Name = "aa", IsDirectory = true }
        ]);

        var result = service.CalculateStatistics();

        Assert.Equal(5_000, result.InternalTrickplaySize);
    }

    private LinkAwareStatisticsService CreateLinkAwareService(string? internalPath, Func<string, bool> linkCheck)
    {
        var loggerMock = TestMockFactory.CreateLogger<MediaStatisticsService>();
        var configHelperMock = TestMockFactory.CreateCleanupConfigHelper();
        configHelperMock.Setup(c => c.GetInternalTrickplayPath()).Returns(internalPath);
        return new LinkAwareStatisticsService(
            _libraryManagerMock.Object,
            _fileSystemMock.Object,
            TestMockFactory.CreatePluginLogService(),
            loggerMock.Object,
            configHelperMock.Object,
            linkCheck);
    }

    /// <summary>
    ///     Testable subclass that answers directory link checks from a callback, so link handling is covered without real filesystem links.
    /// </summary>
    private sealed class LinkAwareStatisticsService(
        ILibraryManager libraryManager,
        IFileSystem fileSystem,
        Jellyfin.Plugin.JellyfinHelper.Services.PluginLog.IPluginLogService pluginLog,
        ILogger<MediaStatisticsService> logger,
        ICleanupConfigHelper configHelper,
        Func<string, bool> linkCheck)
        : MediaStatisticsService(libraryManager, fileSystem, pluginLog, logger, configHelper)
    {
        internal override bool IsReparsePoint(string path) => linkCheck(path);
    }

    [Fact]
    public void CalculateStatistics_DirectorySymlinkCycle_TerminatesAndCountsOnce()
    {
        // A subdirectory linking back at its parent must terminate instead of
        // recursing until the stack overflows; the video counts once.
        var libraryPath = TestPath("media", "movies");
        var subPath = TestPath("media", "movies", "Season");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var video = new FileSystemMetadata
        {
            FullName = TestPath("media", "movies", "Film.mkv"),
            Name = "Film.mkv",
            Length = 1_000_000_000,
            IsDirectory = false
        };
        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns([video]);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([
            new FileSystemMetadata { FullName = subPath, Name = "Season", IsDirectory = true }
        ]);
        _fileSystemMock.Setup(f => f.GetFiles(subPath)).Returns([]);
        _fileSystemMock.Setup(f => f.GetDirectories(subPath)).Returns([
            new FileSystemMetadata { FullName = libraryPath, Name = "movies", IsDirectory = true }
        ]);

        var result = _service.CalculateStatistics();

        Assert.Equal(1, result.Libraries[0].VideoFileCount);
        Assert.Equal(1_000_000_000, result.Libraries[0].VideoSize);
    }

    [Fact]
    public void CalculateStatistics_InvalidSubdirectoryPath_SkippedWithoutAbortingScan()
    {
        // Un-normalizable directory names (embedded null) never reach the trash
        // checks or the recursion; the rest of the library still scans.
        var libraryPath = TestPath("media", "movies");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var video = new FileSystemMetadata
        {
            FullName = TestPath("media", "movies", "Film.mkv"),
            Name = "Film.mkv",
            Length = 1_000_000_000,
            IsDirectory = false
        };
        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns([video]);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([
            new FileSystemMetadata { FullName = libraryPath + Path.DirectorySeparatorChar + "\0bad", Name = "bad", IsDirectory = true }
        ]);

        var result = _service.CalculateStatistics();

        Assert.Equal(1, result.Libraries[0].VideoFileCount);
        Assert.Equal(1_000_000_000, result.Libraries[0].VideoSize);
    }

    [Fact]
    public void CalculateStatistics_TrashFolderNameCase_RespectsOsCaseSensitivity()
    {
        // Linux filesystems are case-sensitive: a differently-cased directory holds
        // real media instead of trash. Windows stays case-insensitive.
        var libraryPath = TestPath("media", "movies");
        var oddDir = TestPath("media", "movies", ".JELLYFIN-TRASH");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var video = new FileSystemMetadata
        {
            FullName = TestPath("media", "movies", ".JELLYFIN-TRASH", "Film.mkv"),
            Name = "Film.mkv",
            Length = 1_000_000_000,
            IsDirectory = false
        };
        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns([]);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([
            new FileSystemMetadata { FullName = oddDir, Name = ".JELLYFIN-TRASH", IsDirectory = true }
        ]);
        _fileSystemMock.Setup(f => f.GetFiles(oddDir)).Returns([video]);
        _fileSystemMock.Setup(f => f.GetDirectories(oddDir)).Returns([]);

        var configHelperMock = TestMockFactory.CreateCleanupConfigHelper(
            new PluginConfiguration { TrashFolderPath = ".jellyfin-trash" });
        var loggerMock = TestMockFactory.CreateLogger<MediaStatisticsService>();
        var service = new MediaStatisticsService(
            _libraryManagerMock.Object,
            _fileSystemMock.Object,
            TestMockFactory.CreatePluginLogService(),
            loggerMock.Object,
            configHelperMock.Object);

        var result = service.CalculateStatistics();

        if (OperatingSystem.IsLinux())
        {
            Assert.Equal(1, result.Libraries[0].VideoFileCount);
        }
        else
        {
            Assert.Equal(0, result.Libraries[0].VideoFileCount);
        }
    }

    [Fact]
    public void CalculateStatistics_StrmStub_UnknownBitrateNotLowTier()
    {
        // A .strm link is a bytes-long text stub, not media: without a stream bitrate
        // or runtime it lands in Unknown instead of polluting the lowest tier.
        var libraryPath = TestPath("media", "movies");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var stub = new FileSystemMetadata
        {
            FullName = TestPath("media", "movies", "Remote.mkv.strm"),
            Name = "Remote.mkv.strm",
            Length = 120,
            IsDirectory = false
        };
        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns([stub]);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        var result = _service.CalculateStatistics();

        Assert.Equal(1, result.Libraries[0].VideoFileCount);
        Assert.Equal(1, result.Libraries[0].VideoBitrateTiers["Unknown"]);
        Assert.Equal(1, result.Libraries[0].ContainerFormats["STRM"]);
    }

    [Fact]
    public void CalculateStatistics_UnrecognizedFiles_CountedAsOther()
    {
        var libraryPath = TestPath("media", "movies");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var txtFile = new FileSystemMetadata
        {
            FullName = TestPath("media", "movies", "readme.txt"),
            Name = "readme.txt",
            Length = 1_000,
            IsDirectory = false
        };

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns([txtFile]);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        var result = _service.CalculateStatistics();

        Assert.Equal(1_000, result.Libraries[0].OtherSize);
        Assert.Equal(1, result.Libraries[0].OtherFileCount);
    }

    [Fact]
    public void CalculateStatistics_FileSizes_TracksVideoFilesButNotSubtitlesOrImages()
    {
        // FileSizes drives the Statistics tab's "largest files" curated view. It must contain every
        // video file (so a 4K remux actually surfaces as "largest"), and must NOT contain subtitle
        // or image files - broadening this to every file type would silently double the in-memory
        // footprint on large libraries for a dimension nothing ever reads.
        var libraryPath = TestPath("media", "movies");
        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var videoPath = TestPath("media", "movies", "Film.mkv");
        var subtitlePath = TestPath("media", "movies", "Film.srt");
        var imagePath = TestPath("media", "movies", "poster.jpg");

        var files = new[]
        {
            new FileSystemMetadata { FullName = videoPath, Name = "Film.mkv", Length = 4_000_000_000, IsDirectory = false },
            new FileSystemMetadata { FullName = subtitlePath, Name = "Film.srt", Length = 50_000, IsDirectory = false },
            new FileSystemMetadata { FullName = imagePath, Name = "poster.jpg", Length = 200_000, IsDirectory = false },
        };

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns(files);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        var stats = _service.CalculateStatistics().Libraries[0];

        Assert.Equal(4_000_000_000, stats.FileSizes[videoPath]);
        Assert.False(stats.FileSizes.ContainsKey(subtitlePath));
        Assert.False(stats.FileSizes.ContainsKey(imagePath));
    }

    [Fact]
    public void CalculateStatistics_FileSizes_TracksAudioFiles()
    {
        var libraryPath = TestPath("media", "music");
        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Music",
            CollectionType = CollectionTypeOptions.music,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var audioPath = TestPath("media", "music", "Song.flac");
        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns([
            new FileSystemMetadata { FullName = audioPath, Name = "Song.flac", Length = 30_000_000, IsDirectory = false }
        ]);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        var stats = _service.CalculateStatistics().Libraries[0];

        Assert.Equal(30_000_000, stats.FileSizes[audioPath]);
    }

    [Fact]
    public void CalculateStatistics_EbookFiles_CountedAsBooksNotOther()
    {
        var libraryPath = TestPath("media", "books");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Books",
            CollectionType = CollectionTypeOptions.books,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var epub = new FileSystemMetadata { FullName = TestPath("media", "books", "novel.epub"), Name = "novel.epub", Length = 2_000, IsDirectory = false };
        var pdf = new FileSystemMetadata { FullName = TestPath("media", "books", "manual.pdf"), Name = "manual.pdf", Length = 3_000, IsDirectory = false };
        var cbz = new FileSystemMetadata { FullName = TestPath("media", "books", "comic.cbz"), Name = "comic.cbz", Length = 5_000, IsDirectory = false };

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns([epub, pdf, cbz]);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        var result = _service.CalculateStatistics();

        var lib = result.Libraries[0];
        Assert.Equal(3, lib.BookFileCount);
        Assert.Equal(10_000, lib.BookSize);
        Assert.Equal(2_000, lib.FileSizes[TestPath("media", "books", "novel.epub")]);
        // eBooks must NOT land in the generic Other bucket.
        Assert.Equal(0, lib.OtherFileCount);
        Assert.Equal(0, lib.OtherSize);
    }

    [Fact]
    public void CalculateStatistics_BookLibraryWithMixedSidecars_BucketsStaySeparate()
    {
        // A real book folder holds more than eBooks: the cover lands in Images,
        // book.nfo in NFO and notes.txt in Other - each bucket byte-exact, so the
        // Overview row (Images / Books / Other cells) shows truthful numbers and
        // the Total is their exact sum.
        var libraryPath = TestPath("media", "books");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Books",
            CollectionType = CollectionTypeOptions.books,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var epub = new FileSystemMetadata { FullName = TestPath("media", "books", "novel.epub"), Name = "novel.epub", Length = 2_000, IsDirectory = false };
        var pdf = new FileSystemMetadata { FullName = TestPath("media", "books", "manual.pdf"), Name = "manual.pdf", Length = 3_000, IsDirectory = false };
        var cbz = new FileSystemMetadata { FullName = TestPath("media", "books", "comic.cbz"), Name = "comic.cbz", Length = 5_000, IsDirectory = false };
        var cover = new FileSystemMetadata { FullName = TestPath("media", "books", "cover.jpg"), Name = "cover.jpg", Length = 1_000, IsDirectory = false };
        var nfo = new FileSystemMetadata { FullName = TestPath("media", "books", "book.nfo"), Name = "book.nfo", Length = 500, IsDirectory = false };
        var notes = new FileSystemMetadata { FullName = TestPath("media", "books", "notes.txt"), Name = "notes.txt", Length = 250, IsDirectory = false };

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns([epub, pdf, cbz, cover, nfo, notes]);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        var result = _service.CalculateStatistics();

        var lib = result.Libraries[0];
        Assert.Equal(10_000, lib.BookSize);
        Assert.Equal(3, lib.BookFileCount);
        Assert.Equal(1_000, lib.ImageSize);
        Assert.Equal(1, lib.ImageFileCount);
        Assert.Equal(500, lib.NfoSize);
        Assert.Equal(1, lib.NfoFileCount);
        Assert.Equal(250, lib.OtherSize);
        Assert.Equal(1, lib.OtherFileCount);
        Assert.Equal(11_750, lib.TotalSize);
    }

    [Fact]
    public void CalculateStatistics_EbookFiles_ProduceFormatBreakdown()
    {
        var libraryPath = TestPath("media", "books");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Books",
            CollectionType = CollectionTypeOptions.books,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var epub1 = new FileSystemMetadata { FullName = TestPath("media", "books", "a.epub"), Name = "a.epub", Length = 1_000, IsDirectory = false };
        var epub2 = new FileSystemMetadata { FullName = TestPath("media", "books", "b.epub"), Name = "b.epub", Length = 1_500, IsDirectory = false };
        var pdf = new FileSystemMetadata { FullName = TestPath("media", "books", "c.pdf"), Name = "c.pdf", Length = 4_000, IsDirectory = false };

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns([epub1, epub2, pdf]);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        var result = _service.CalculateStatistics();

        var lib = result.Libraries[0];
        Assert.Equal(2, lib.BookFormats["EPUB"]);
        Assert.Equal(1, lib.BookFormats["PDF"]);
        Assert.Equal(2_500, lib.BookFormatSizes["EPUB"]);
        Assert.Equal(4_000, lib.BookFormatSizes["PDF"]);

        // Per-format file paths back the codec-tab drill-down (was missing, so the
        // book drill-down always rendered "No files found").
        Assert.Equal(2, lib.BookFormatPaths["EPUB"].Count);
        Assert.Single(lib.BookFormatPaths["PDF"]);
        Assert.Contains(TestPath("media", "books", "a.epub"), lib.BookFormatPaths["EPUB"]);
        Assert.Contains(TestPath("media", "books", "b.epub"), lib.BookFormatPaths["EPUB"]);
        Assert.Contains(TestPath("media", "books", "c.pdf"), lib.BookFormatPaths["PDF"]);

        // BookRootPaths exposes the library root so the drill-down can trim a common prefix.
        Assert.Contains(libraryPath, result.BookRootPaths);

        // Aggregated result-level breakdown mirrors the per-library data.
        Assert.Equal(2, result.TotalBookFormats["EPUB"]);
        Assert.Equal(3, result.TotalBookFileCount);
    }

    [Fact]
    public void CalculateStatistics_BookLibrary_PopulatesBooksCollection()
    {
        var libraryPath = TestPath("media", "books");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Books",
            CollectionType = CollectionTypeOptions.books,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var epub = new FileSystemMetadata { FullName = TestPath("media", "books", "novel.epub"), Name = "novel.epub", Length = 2_000, IsDirectory = false };
        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns([epub]);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        var result = _service.CalculateStatistics();

        // A Book library is routed to result.Books (so the UI can show a Books section) and NOT
        // to Other/Movies/Music.
        Assert.Single(result.Books);
        Assert.Empty(result.Other);
        Assert.Empty(result.Music);
        Assert.Empty(result.Movies);
    }

    [Fact]
    public void CalculateStatistics_NoBookLibrary_LeavesBooksCollectionEmpty()
    {
        // With no Book library, result.Books stays empty so the UI renders no Books section.
        var libraryPath = TestPath("media", "movies");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var mkv = new FileSystemMetadata { FullName = TestPath("media", "movies", "film.mkv"), Name = "film.mkv", Length = 9_000, IsDirectory = false };
        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns([mkv]);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        var result = _service.CalculateStatistics();

        Assert.Empty(result.Books);
        Assert.Equal(0, result.TotalBookFileCount);
    }

    [Fact]
    public void CalculateStatistics_RecursiveDirectoryTraversal_AccumulatesSizes()
    {
        var libraryPath = TestPath("media", "movies");
        var subDirPath = TestPath("media", "movies", "Film");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        // Root has no files
        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns([]);

        var subDir = new FileSystemMetadata
        {
            FullName = subDirPath,
            Name = "Film",
            IsDirectory = true
        };
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([subDir]);

        // Subdirectory has a video file
        var videoFile = new FileSystemMetadata
        {
            FullName = TestPath("media", "movies", "Film", "Film.mkv"),
            Name = "Film.mkv",
            Length = 4_000_000_000,
            IsDirectory = false
        };
        _fileSystemMock.Setup(f => f.GetFiles(subDirPath)).Returns([videoFile]);
        _fileSystemMock.Setup(f => f.GetDirectories(subDirPath)).Returns([]);

        var result = _service.CalculateStatistics();

        Assert.Equal(4_000_000_000, result.TotalMovieVideoSize);
    }

    [Fact]
    public void CalculateStatistics_IoExceptionInDirectory_ContinuesGracefully()
    {
        var libraryPath = TestPath("media", "movies");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Throws(new IOException("Access denied"));

        var result = _service.CalculateStatistics();

        // Should not throw, stats should be zero
        var resultLibrary = Assert.Single(result.Libraries);
        Assert.Equal(0, resultLibrary.VideoSize);
    }

    [Fact]
    public void CalculateStatistics_UnauthorizedAccessInDirectory_ContinuesGracefully()
    {
        var libraryPath = TestPath("media", "movies");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Throws(new UnauthorizedAccessException("Forbidden"));

        var result = _service.CalculateStatistics();

        var resultLibrary = Assert.Single(result.Libraries);
        Assert.Equal(0, resultLibrary.VideoSize);
    }

    [Fact]
    public void CalculateStatistics_MultipleLibraries_AggregatedCorrectly()
    {
        var moviePath = TestPath("media", "movies");
        var tvPath = TestPath("media", "tv");

        var movieFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [moviePath]
        };
        var tvFolder = new VirtualFolderInfo
        {
            Name = "TV Shows",
            CollectionType = CollectionTypeOptions.tvshows,
            Locations = [tvPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([movieFolder, tvFolder]);

        var movieFile = new FileSystemMetadata
        {
            FullName = TestPath("media", "movies", "Film.mkv"),
            Name = "Film.mkv",
            Length = 2_000_000_000,
            IsDirectory = false
        };

        var tvFile = new FileSystemMetadata
        {
            FullName = TestPath("media", "tv", "Episode.mkv"),
            Name = "Episode.mkv",
            Length = 500_000_000,
            IsDirectory = false
        };

        _fileSystemMock.Setup(f => f.GetFiles(moviePath)).Returns([movieFile]);
        _fileSystemMock.Setup(f => f.GetDirectories(moviePath)).Returns([]);
        _fileSystemMock.Setup(f => f.GetFiles(tvPath)).Returns([tvFile]);
        _fileSystemMock.Setup(f => f.GetDirectories(tvPath)).Returns([]);

        var result = _service.CalculateStatistics();

        Assert.Equal(2, result.Libraries.Count);
        Assert.Single(result.Movies);
        Assert.Single(result.TvShows);
        Assert.Equal(2_000_000_000, result.TotalMovieVideoSize);
        Assert.Equal(500_000_000, result.TotalTvShowVideoSize);
    }

    [Fact]
    public void CalculateStatistics_HomeVideosLibrary_ClassifiedAsMovies()
    {
        var libraryPath = TestPath("media", "homevideos");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Home Videos",
            CollectionType = CollectionTypeOptions.homevideos,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var videoFile = new FileSystemMetadata
        {
            FullName = TestPath("media", "homevideos", "vacation.mp4"),
            Name = "vacation.mp4",
            Length = 1_000_000_000,
            IsDirectory = false
        };

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns([videoFile]);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        var result = _service.CalculateStatistics();

        Assert.Single(result.Movies);
        Assert.Empty(result.TvShows);
        Assert.Equal(1_000_000_000, result.TotalMovieVideoSize);
    }

    [Fact]
    public void CalculateStatistics_NullCollectionType_ClassifiedAsOther()
    {
        var libraryPath = TestPath("media", "misc");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Misc",
            CollectionType = null,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns([]);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        var result = _service.CalculateStatistics();

        Assert.Single(result.Other);
        Assert.Empty(result.Movies);
        Assert.Empty(result.TvShows);
        Assert.Empty(result.Music);
    }

    [Fact]
    public void CalculateStatistics_MixedFileTypes_AllCategorizedCorrectly()
    {
        var libraryPath = TestPath("media", "movies");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var files = new[]
        {
            new FileSystemMetadata { FullName = TestPath("media", "movies", "Film.mkv"), Name = "Film.mkv", Length = 1_000_000_000, IsDirectory = false },
            new FileSystemMetadata { FullName = TestPath("media", "movies", "Film.srt"), Name = "Film.srt", Length = 50_000, IsDirectory = false },
            new FileSystemMetadata { FullName = TestPath("media", "movies", "poster.jpg"), Name = "poster.jpg", Length = 200_000, IsDirectory = false },
            new FileSystemMetadata { FullName = TestPath("media", "movies", "Film.nfo"), Name = "Film.nfo", Length = 10_000, IsDirectory = false },
            new FileSystemMetadata { FullName = TestPath("media", "movies", "theme.mp3"), Name = "theme.mp3", Length = 5_000_000, IsDirectory = false },
            new FileSystemMetadata { FullName = TestPath("media", "movies", "readme.txt"), Name = "readme.txt", Length = 1_000, IsDirectory = false }
        };

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns(files);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        var result = _service.CalculateStatistics();
        var stats = result.Libraries[0];

        Assert.Equal(1_000_000_000, stats.VideoSize);
        Assert.Equal(1, stats.VideoFileCount);
        Assert.Equal(50_000, stats.SubtitleSize);
        Assert.Equal(1, stats.SubtitleFileCount);
        Assert.Equal(200_000, stats.ImageSize);
        Assert.Equal(1, stats.ImageFileCount);
        Assert.Equal(10_000, stats.NfoSize);
        Assert.Equal(1, stats.NfoFileCount);
        Assert.Equal(5_000_000, stats.AudioSize);
        Assert.Equal(1, stats.AudioFileCount);
        Assert.Equal(1_000, stats.OtherSize);
        Assert.Equal(1, stats.OtherFileCount);
    }

    [Fact]
    public void CalculateStatistics_TrickplayFolderCaseInsensitive_Detected()
    {
        var libraryPath = TestPath("media", "movies");
        var trickplayPath = TestPath("media", "movies", "Film.TRICKPLAY");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns([]);

        var trickplayDir = new FileSystemMetadata
        {
            FullName = trickplayPath,
            Name = "Film.TRICKPLAY",
            IsDirectory = true
        };
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([trickplayDir]);

        var trickplayFile = new FileSystemMetadata
        {
            FullName = TestPath("media", "movies", "Film.TRICKPLAY", "001.jpg"),
            Name = "001.jpg",
            Length = 10_000,
            IsDirectory = false
        };
        _fileSystemMock.Setup(f => f.GetFiles(trickplayPath)).Returns([trickplayFile]);
        _fileSystemMock.Setup(f => f.GetDirectories(trickplayPath)).Returns([]);

        var result = _service.CalculateStatistics();

        Assert.Equal(10_000, result.Libraries[0].TrickplaySize);
        Assert.Equal(1, result.Libraries[0].TrickplayFolderCount);
    }

    [Fact]
    public void CalculateStatistics_NestedTrickplayFolder_SizeIncludesSubdirectories()
    {
        var libraryPath = TestPath("media", "movies");
        var trickplayPath = TestPath("media", "movies", "Film.trickplay");
        var trickplaySubDir = TestPath("media", "movies", "Film.trickplay", "320");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns([]);

        var trickplayDir = new FileSystemMetadata
        {
            FullName = trickplayPath,
            Name = "Film.trickplay",
            IsDirectory = true
        };
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([trickplayDir]);

        // Trickplay root files
        var rootFile = new FileSystemMetadata
        {
            FullName = TestPath("media", "movies", "Film.trickplay", "index.bif"),
            Name = "index.bif",
            Length = 5_000,
            IsDirectory = false
        };
        _fileSystemMock.Setup(f => f.GetFiles(trickplayPath)).Returns([rootFile]);

        // Trickplay subdirectory
        var subDir = new FileSystemMetadata
        {
            FullName = trickplaySubDir,
            Name = "320",
            IsDirectory = true
        };
        _fileSystemMock.Setup(f => f.GetDirectories(trickplayPath)).Returns([subDir]);

        var subFile = new FileSystemMetadata
        {
            FullName = TestPath("media", "movies", "Film.trickplay", "320", "001.jpg"),
            Name = "001.jpg",
            Length = 15_000,
            IsDirectory = false
        };
        _fileSystemMock.Setup(f => f.GetFiles(trickplaySubDir)).Returns([subFile]);
        _fileSystemMock.Setup(f => f.GetDirectories(trickplaySubDir)).Returns([]);

        var result = _service.CalculateStatistics();

        Assert.Equal(20_000, result.Libraries[0].TrickplaySize);
    }

    [Fact]
    public void CalculateStatistics_LibraryPaths_PreservedInResult()
    {
        var libraryPath1 = TestPath("media", "movies1");
        var libraryPath2 = TestPath("media", "movies2");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "My Movie Collections",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath1, libraryPath2]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        _fileSystemMock.Setup(f => f.GetFiles(It.IsAny<string>())).Returns([]);
        _fileSystemMock.Setup(f => f.GetDirectories(It.IsAny<string>())).Returns([]);

        var result = _service.CalculateStatistics();

        var resultLibrary = Assert.Single(result.Libraries);
        Assert.Equal(2, resultLibrary.RootPaths.Count);
        Assert.Contains(libraryPath1, resultLibrary.RootPaths);
        Assert.Contains(libraryPath2, resultLibrary.RootPaths);

        Assert.Contains(libraryPath1, result.MovieRootPaths);
        Assert.Contains(libraryPath2, result.MovieRootPaths);
    }

    [Fact]
    public void CalculateStatistics_LibraryName_PreservedInResult()
    {
        var libraryPath = TestPath("media", "movies");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "My Movie Collection",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns([]);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        var result = _service.CalculateStatistics();

        Assert.Equal("My Movie Collection", result.Libraries[0].LibraryName);
        Assert.Equal("movies", result.Libraries[0].CollectionType);
    }

    [Fact]
    public void LibraryStatistics_TotalSize_SumsAllCategories()
    {
        var stats = new LibraryStatistics
        {
            VideoSize = 1000,
            SubtitleSize = 200,
            ImageSize = 100,
            NfoSize = 50,
            AudioSize = 500,
            TrickplaySize = 300,
            OtherSize = 25
        };

        Assert.Equal(2175, stats.TotalSize);
    }

    [Fact]
    public void CalculateStatistics_VideoFiles_TracksContainerFormats()
    {
        var libraryPath = TestPath("media", "movies");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var files = new[]
        {
            new FileSystemMetadata { FullName = TestPath("media", "movies", "Film1.mkv"), Name = "Film1.mkv", Length = 1000, IsDirectory = false },
            new FileSystemMetadata { FullName = TestPath("media", "movies", "Film2.mkv"), Name = "Film2.mkv", Length = 2000, IsDirectory = false },
            new FileSystemMetadata { FullName = TestPath("media", "movies", "Film3.mp4"), Name = "Film3.mp4", Length = 3000, IsDirectory = false },
        };

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns(files);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        var result = _service.CalculateStatistics();
        var stats = result.Libraries[0];

        Assert.Equal(2, stats.ContainerFormats["MKV"]);
        Assert.Equal(1, stats.ContainerFormats["MP4"]);
        Assert.Equal(3000, stats.ContainerSizes["MKV"]);
        Assert.Equal(3000, stats.ContainerSizes["MP4"]);

        // Verify container format paths are tracked
        Assert.Equal(2, stats.ContainerFormatPaths["MKV"].Count);
        Assert.Single(stats.ContainerFormatPaths["MP4"]);
        Assert.Contains(TestPath("media", "movies", "Film1.mkv"), stats.ContainerFormatPaths["MKV"]);
        Assert.Contains(TestPath("media", "movies", "Film2.mkv"), stats.ContainerFormatPaths["MKV"]);
        Assert.Contains(TestPath("media", "movies", "Film3.mp4"), stats.ContainerFormatPaths["MP4"]);
    }

    [Fact]
    public void CalculateStatistics_AudioFiles_TracksMusicAudioCodecs()
    {
        var libraryPath = TestPath("media", "music");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Music",
            CollectionType = CollectionTypeOptions.music,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var files = new[]
        {
            new FileSystemMetadata { FullName = TestPath("media", "music", "Song1.flac"), Name = "Song1.flac", Length = 30_000_000, IsDirectory = false },
            new FileSystemMetadata { FullName = TestPath("media", "music", "Song2.flac"), Name = "Song2.flac", Length = 25_000_000, IsDirectory = false },
            new FileSystemMetadata { FullName = TestPath("media", "music", "Song3.mp3"), Name = "Song3.mp3", Length = 5_000_000, IsDirectory = false },
        };

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns(files);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        var result = _service.CalculateStatistics();
        var stats = result.Libraries[0];

        Assert.Equal(2, stats.MusicAudioCodecs["FLAC"]);
        Assert.Equal(1, stats.MusicAudioCodecs["MP3"]);
        Assert.Equal(55_000_000, stats.MusicAudioCodecSizes["FLAC"]);
        Assert.Equal(5_000_000, stats.MusicAudioCodecSizes["MP3"]);

        // Verify music audio codec paths are tracked
        Assert.Equal(2, stats.MusicAudioCodecPaths["FLAC"].Count);
        Assert.Single(stats.MusicAudioCodecPaths["MP3"]);
        Assert.Contains(TestPath("media", "music", "Song1.flac"), stats.MusicAudioCodecPaths["FLAC"]);
        Assert.Contains(TestPath("media", "music", "Song2.flac"), stats.MusicAudioCodecPaths["FLAC"]);
        Assert.Contains(TestPath("media", "music", "Song3.mp3"), stats.MusicAudioCodecPaths["MP3"]);
    }

    [Fact]
    public void CalculateStatistics_VideoWithoutSubtitles_CountedInHealthCheck()
    {
        var libraryPath = TestPath("media", "movies");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var files = new[]
        {
            new FileSystemMetadata { FullName = TestPath("media", "movies", "Film.mkv"), Name = "Film.mkv", Length = 1_000_000, IsDirectory = false },
            new FileSystemMetadata { FullName = TestPath("media", "movies", "poster.jpg"), Name = "poster.jpg", Length = 100_000, IsDirectory = false },
            new FileSystemMetadata { FullName = TestPath("media", "movies", "Film.nfo"), Name = "Film.nfo", Length = 5_000, IsDirectory = false },
        };

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns(files);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        var result = _service.CalculateStatistics();
        var stats = result.Libraries[0];

        Assert.Equal(1, stats.VideosWithoutSubtitles);
        Assert.Equal(0, stats.VideosWithoutImages);
        Assert.Equal(0, stats.VideosWithoutNfo);

        // Verify paths are populated
        Assert.Single(stats.VideosWithoutSubtitlesPaths);
        Assert.Contains(TestPath("media", "movies", "Film.mkv"), stats.VideosWithoutSubtitlesPaths);
        Assert.Empty(stats.VideosWithoutImagesPaths);
        Assert.Empty(stats.VideosWithoutNfoPaths);
    }

    [Fact]
    public void CalculateStatistics_VideoWithAllMetadata_NoHealthWarnings()
    {
        var libraryPath = TestPath("media", "movies");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var files = new[]
        {
            new FileSystemMetadata { FullName = TestPath("media", "movies", "Film.mkv"), Name = "Film.mkv", Length = 1_000_000, IsDirectory = false },
            new FileSystemMetadata { FullName = TestPath("media", "movies", "Film.srt"), Name = "Film.srt", Length = 50_000, IsDirectory = false },
            new FileSystemMetadata { FullName = TestPath("media", "movies", "poster.jpg"), Name = "poster.jpg", Length = 100_000, IsDirectory = false },
            new FileSystemMetadata { FullName = TestPath("media", "movies", "Film.nfo"), Name = "Film.nfo", Length = 5_000, IsDirectory = false },
        };

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns(files);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        var result = _service.CalculateStatistics();
        var stats = result.Libraries[0];

        Assert.Equal(0, stats.VideosWithoutSubtitles);
        Assert.Equal(0, stats.VideosWithoutImages);
        Assert.Equal(0, stats.VideosWithoutNfo);
        Assert.Equal(0, stats.OrphanedMetadataDirectories);

        // Verify path lists are empty when no health issues
        Assert.Empty(stats.VideosWithoutSubtitlesPaths);
        Assert.Empty(stats.VideosWithoutImagesPaths);
        Assert.Empty(stats.VideosWithoutNfoPaths);
        Assert.Empty(stats.OrphanedMetadataDirectoriesPaths);
    }

    [Fact]
    public void CalculateStatistics_OrphanedMetadata_DetectedCorrectly()
    {
        var libraryPath = TestPath("media", "movies");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        // Directory with subtitles but no video
        var files = new[]
        {
            new FileSystemMetadata { FullName = TestPath("media", "movies", "Film.srt"), Name = "Film.srt", Length = 50_000, IsDirectory = false },
            new FileSystemMetadata { FullName = TestPath("media", "movies", "Film.nfo"), Name = "Film.nfo", Length = 5_000, IsDirectory = false },
        };

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns(files);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        var result = _service.CalculateStatistics();
        var stats = result.Libraries[0];

        Assert.Equal(1, stats.OrphanedMetadataDirectories);

        // Verify orphaned metadata path is recorded
        Assert.Single(stats.OrphanedMetadataDirectoriesPaths);
        Assert.Contains(libraryPath, stats.OrphanedMetadataDirectoriesPaths);
    }

    [Fact]
    public void CalculateStatistics_HealthCheckPaths_MultipleVideosWithoutSubtitles_AllPathsRecorded()
    {
        var libraryPath = TestPath("media", "movies");
        var subDirPath = TestPath("media", "movies", "SubFolder");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        // Root: video without subtitles but with image and nfo
        var rootFiles = new[]
        {
            new FileSystemMetadata { FullName = TestPath("media", "movies", "Film1.mkv"), Name = "Film1.mkv", Length = 1_000_000, IsDirectory = false },
            new FileSystemMetadata { FullName = TestPath("media", "movies", "poster.jpg"), Name = "poster.jpg", Length = 100_000, IsDirectory = false },
            new FileSystemMetadata { FullName = TestPath("media", "movies", "Film1.nfo"), Name = "Film1.nfo", Length = 5_000, IsDirectory = false },
        };
        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns(rootFiles);

        var subDir = new FileSystemMetadata { FullName = subDirPath, Name = "SubFolder", IsDirectory = true };
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([subDir]);

        // SubFolder: video without subtitles and without images
        var subFiles = new[]
        {
            new FileSystemMetadata { FullName = TestPath("media", "movies", "SubFolder", "Film2.mkv"), Name = "Film2.mkv", Length = 2_000_000, IsDirectory = false },
            new FileSystemMetadata { FullName = TestPath("media", "movies", "SubFolder", "Film2.nfo"), Name = "Film2.nfo", Length = 3_000, IsDirectory = false },
        };
        _fileSystemMock.Setup(f => f.GetFiles(subDirPath)).Returns(subFiles);
        _fileSystemMock.Setup(f => f.GetDirectories(subDirPath)).Returns([]);

        var result = _service.CalculateStatistics();
        var stats = result.Libraries[0];

        // Both videos lack subtitles
        Assert.Equal(2, stats.VideosWithoutSubtitles);
        Assert.Equal(2, stats.VideosWithoutSubtitlesPaths.Count);
        Assert.Contains(TestPath("media", "movies", "Film1.mkv"), stats.VideosWithoutSubtitlesPaths);
        Assert.Contains(TestPath("media", "movies", "SubFolder", "Film2.mkv"), stats.VideosWithoutSubtitlesPaths);

        // Only SubFolder video lacks images
        Assert.Equal(1, stats.VideosWithoutImages);
        Assert.Single(stats.VideosWithoutImagesPaths);
        Assert.Contains(TestPath("media", "movies", "SubFolder", "Film2.mkv"), stats.VideosWithoutImagesPaths);

        // Both have NFO
        Assert.Equal(0, stats.VideosWithoutNfo);
        Assert.Empty(stats.VideosWithoutNfoPaths);
    }

    [Fact]
    public void CalculateStatistics_HealthCheckPaths_VideoWithoutNfo_PathRecorded()
    {
        var libraryPath = TestPath("media", "movies");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var files = new[]
        {
            new FileSystemMetadata { FullName = TestPath("media", "movies", "Film.mkv"), Name = "Film.mkv", Length = 1_000_000, IsDirectory = false },
            new FileSystemMetadata { FullName = TestPath("media", "movies", "Film.srt"), Name = "Film.srt", Length = 50_000, IsDirectory = false },
            new FileSystemMetadata { FullName = TestPath("media", "movies", "poster.jpg"), Name = "poster.jpg", Length = 100_000, IsDirectory = false },
            // no .nfo file
        };

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns(files);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        var result = _service.CalculateStatistics();
        var stats = result.Libraries[0];

        Assert.Equal(1, stats.VideosWithoutNfo);
        Assert.Single(stats.VideosWithoutNfoPaths);
        Assert.Contains(TestPath("media", "movies", "Film.mkv"), stats.VideosWithoutNfoPaths);
        Assert.Equal(0, stats.VideosWithoutSubtitles);
        Assert.Empty(stats.VideosWithoutSubtitlesPaths);
    }

    [Fact]
    public void CalculateStatistics_HealthCheckPaths_VideoWithoutImages_PathRecorded()
    {
        var libraryPath = TestPath("media", "movies");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var files = new[]
        {
            new FileSystemMetadata { FullName = TestPath("media", "movies", "Film.mkv"), Name = "Film.mkv", Length = 1_000_000, IsDirectory = false },
            new FileSystemMetadata { FullName = TestPath("media", "movies", "Film.srt"), Name = "Film.srt", Length = 50_000, IsDirectory = false },
            new FileSystemMetadata { FullName = TestPath("media", "movies", "Film.nfo"), Name = "Film.nfo", Length = 5_000, IsDirectory = false },
            // no image file
        };

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns(files);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        var result = _service.CalculateStatistics();
        var stats = result.Libraries[0];

        Assert.Equal(1, stats.VideosWithoutImages);
        Assert.Single(stats.VideosWithoutImagesPaths);
        Assert.Contains(TestPath("media", "movies", "Film.mkv"), stats.VideosWithoutImagesPaths);
    }

    [Fact]
    public void CalculateStatistics_HealthCheckPaths_BoxsetLibrary_NoPathsRecorded()
    {
        var boxsetPath = TestPath("config", "data", "collections");

        var boxsetFolder = new VirtualFolderInfo
        {
            Name = "Collections",
            CollectionType = CollectionTypeOptions.boxsets,
            Locations = [boxsetPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([boxsetFolder]);

        var posterFile = new FileSystemMetadata
        {
            FullName = TestPath("config", "data", "collections", "poster.jpg"),
            Name = "poster.jpg",
            Length = 200_000,
            IsDirectory = false
        };
        _fileSystemMock.Setup(f => f.GetFiles(boxsetPath)).Returns([posterFile]);
        _fileSystemMock.Setup(f => f.GetDirectories(boxsetPath)).Returns([]);

        var result = _service.CalculateStatistics();
        var stats = result.Libraries[0];

        // Boxsets skip health checks, so all path lists should be empty
        Assert.Empty(stats.VideosWithoutSubtitlesPaths);
        Assert.Empty(stats.VideosWithoutImagesPaths);
        Assert.Empty(stats.VideosWithoutNfoPaths);
        Assert.Empty(stats.OrphanedMetadataDirectoriesPaths);
    }

    [Fact]
    public void CalculateStatistics_HealthCheckPaths_MultipleLibraries_PathsSeparatePerLibrary()
    {
        var moviePath = TestPath("media", "movies");
        var tvPath = TestPath("media", "tv");

        var movieFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [moviePath]
        };
        var tvFolder = new VirtualFolderInfo
        {
            Name = "TV Shows",
            CollectionType = CollectionTypeOptions.tvshows,
            Locations = [tvPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([movieFolder, tvFolder]);

        // Movies: video without subtitles
        var movieFiles = new[]
        {
            new FileSystemMetadata { FullName = TestPath("media", "movies", "Film.mkv"), Name = "Film.mkv", Length = 1_000_000, IsDirectory = false },
            new FileSystemMetadata { FullName = TestPath("media", "movies", "poster.jpg"), Name = "poster.jpg", Length = 100_000, IsDirectory = false },
            new FileSystemMetadata { FullName = TestPath("media", "movies", "Film.nfo"), Name = "Film.nfo", Length = 5_000, IsDirectory = false },
        };
        _fileSystemMock.Setup(f => f.GetFiles(moviePath)).Returns(movieFiles);
        _fileSystemMock.Setup(f => f.GetDirectories(moviePath)).Returns([]);

        // TV: video with all metadata
        var tvFiles = new[]
        {
            new FileSystemMetadata { FullName = TestPath("media", "tv", "Episode.mkv"), Name = "Episode.mkv", Length = 500_000, IsDirectory = false },
            new FileSystemMetadata { FullName = TestPath("media", "tv", "Episode.srt"), Name = "Episode.srt", Length = 30_000, IsDirectory = false },
            new FileSystemMetadata { FullName = TestPath("media", "tv", "poster.jpg"), Name = "poster.jpg", Length = 50_000, IsDirectory = false },
            new FileSystemMetadata { FullName = TestPath("media", "tv", "Episode.nfo"), Name = "Episode.nfo", Length = 3_000, IsDirectory = false },
        };
        _fileSystemMock.Setup(f => f.GetFiles(tvPath)).Returns(tvFiles);
        _fileSystemMock.Setup(f => f.GetDirectories(tvPath)).Returns([]);

        var result = _service.CalculateStatistics();

        var movieStats = result.Libraries.First(l => l.LibraryName == "Movies");
        var tvStats = result.Libraries.First(l => l.LibraryName == "TV Shows");

        // Movie library: missing subtitles, path recorded
        Assert.Equal(1, movieStats.VideosWithoutSubtitles);
        Assert.Single(movieStats.VideosWithoutSubtitlesPaths);
        Assert.Contains(TestPath("media", "movies", "Film.mkv"), movieStats.VideosWithoutSubtitlesPaths);

        // TV library: all good, no paths
        Assert.Equal(0, tvStats.VideosWithoutSubtitles);
        Assert.Empty(tvStats.VideosWithoutSubtitlesPaths);
        Assert.Empty(tvStats.VideosWithoutImagesPaths);
        Assert.Empty(tvStats.VideosWithoutNfoPaths);
    }

    [Fact]
    public void CalculateStatistics_VideoWithAudioCodecInFilename_TracksVideoAudioCodecs()
    {
        // Without Jellyfin metadata (no BaseItem in lookup), audio codecs from video files
        // will be "Unknown" and are intentionally NOT tracked in VideoAudioCodecs.
        var libraryPath = TestPath("media", "movies");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var files = new[]
        {
            new FileSystemMetadata { FullName = TestPath("media", "movies", "Film.x265.DTS.1080p.mkv"), Name = "Film.x265.DTS.1080p.mkv", Length = 2_000_000_000, IsDirectory = false },
            new FileSystemMetadata { FullName = TestPath("media", "movies", "Film2.x264.AC3.720p.mkv"), Name = "Film2.x264.AC3.720p.mkv", Length = 1_500_000_000, IsDirectory = false },
            new FileSystemMetadata { FullName = TestPath("media", "movies", "Film3.x265.DTS.4K.mkv"), Name = "Film3.x265.DTS.4K.mkv", Length = 5_000_000_000, IsDirectory = false },
        };

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns(files);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        var result = _service.CalculateStatistics();
        var stats = result.Libraries[0];

        // Without metadata, audio codec is "Unknown" which is filtered out
        Assert.Empty(stats.VideoAudioCodecs);
        Assert.Empty(stats.VideoAudioCodecSizes);
    }

    [Fact]
    public void CalculateStatistics_VideoWithoutAudioCodecInFilename_DoesNotTrackUnknown()
    {
        var libraryPath = TestPath("media", "movies");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var files = new[]
        {
            new FileSystemMetadata { FullName = TestPath("media", "movies", "Film.mkv"), Name = "Film.mkv", Length = 1_000_000_000, IsDirectory = false },
        };

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns(files);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        var result = _service.CalculateStatistics();
        var stats = result.Libraries[0];

        Assert.Empty(stats.VideoAudioCodecs);
        Assert.Empty(stats.VideoAudioCodecSizes);
    }

    [Fact]
    public void CalculateStatistics_OggFile_ClassifiedAsAudio()
    {
        var libraryPath = TestPath("media", "music");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Music",
            CollectionType = CollectionTypeOptions.music,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var files = new[]
        {
            new FileSystemMetadata { FullName = TestPath("media", "music", "Song.ogg"), Name = "Song.ogg", Length = 5_000_000, IsDirectory = false },
        };

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns(files);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        var result = _service.CalculateStatistics();
        var stats = result.Libraries[0];

        Assert.Equal(1, stats.AudioFileCount);
        Assert.Equal(0, stats.VideoFileCount);
        Assert.Equal(5_000_000, stats.AudioSize);
        Assert.Equal(1, stats.MusicAudioCodecs["Vorbis"]);
        Assert.Equal(5_000_000, stats.MusicAudioCodecSizes["Vorbis"]);
    }

    [Fact]
    public void CalculateStatistics_VideoWithCodecInFilename_TracksVideoCodecs()
    {
        // Without Jellyfin metadata (no BaseItem in lookup), codecs and resolutions
        // are "Unknown" since they now come from MediaStream, not from filenames.
        var libraryPath = TestPath("media", "movies");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var files = new[]
        {
            new FileSystemMetadata { FullName = TestPath("media", "movies", "Film.x265.1080p.mkv"), Name = "Film.x265.1080p.mkv", Length = 2_000_000_000, IsDirectory = false },
            new FileSystemMetadata { FullName = TestPath("media", "movies", "Film2.x264.720p.mkv"), Name = "Film2.x264.720p.mkv", Length = 1_500_000_000, IsDirectory = false },
        };

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns(files);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        var result = _service.CalculateStatistics();
        var stats = result.Libraries[0];

        // Without metadata, both are "Unknown"
        Assert.Equal(2, stats.VideoCodecs["Unknown"]);
        Assert.Equal(2, stats.Resolutions["Unknown"]);
    }

    [Fact]
    public void MediaStatisticsResult_Aggregation_SumsCorrectly()
    {
        var result = new MediaStatisticsResult();

        var movieLib = new LibraryStatistics
        {
            LibraryName = "Movies",
            CollectionType = "movies",
            VideoSize = 100,
            VideoFileCount = 5,
            AudioSize = 10,
            AudioFileCount = 2,
        };

        var tvLib = new LibraryStatistics
        {
            LibraryName = "TV",
            CollectionType = "tvshows",
            VideoSize = 200,
            VideoFileCount = 10,
        };

        var musicLib = new LibraryStatistics
        {
            LibraryName = "Music",
            CollectionType = "music",
            AudioSize = 50,
            AudioFileCount = 20,
        };

        result.Libraries.Add(movieLib);
        result.Libraries.Add(tvLib);
        result.Libraries.Add(musicLib);
        result.Movies.Add(movieLib);
        result.TvShows.Add(tvLib);
        result.Music.Add(musicLib);

        Assert.Equal(100, result.TotalMovieVideoSize);
        Assert.Equal(200, result.TotalTvShowVideoSize);
        Assert.Equal(50, result.TotalMusicAudioSize);
        Assert.Equal(15, result.TotalVideoFileCount);
        Assert.Equal(22, result.TotalAudioFileCount);
    }

    [Theory]
    [InlineData(null, false)]
    [InlineData("", false)]
    [InlineData("   ", false)]
    public void PathValidator_IsSafePath_RejectsEmptyInput(string? path, bool expected)
    {
        Assert.Equal(expected, PathValidator.IsSafePath(path, "/base"));
    }

    [Fact]
    public void PathValidator_IsSafePath_RejectsTraversal()
    {
        Assert.False(PathValidator.IsSafePath("/base/../etc/passwd", "/base"));
        Assert.False(PathValidator.IsSafePath("/base/sub/../../etc", "/base"));
    }

    [Fact]
    public void PathValidator_IsSafePath_RejectsNullBytes()
    {
        Assert.False(PathValidator.IsSafePath("/base/file\0.txt", "/base"));
    }

    [Fact]
    public void PathValidator_SanitizeFileName_RemovesDirectoryComponents()
    {
        var result = PathValidator.SanitizeFileName("../../etc/passwd");
        Assert.Equal("passwd", result);
    }

    [Fact]
    public void PathValidator_SanitizeFileName_HandlesEmptyInput()
    {
        Assert.Equal("export", PathValidator.SanitizeFileName(""));
        Assert.Equal("export", PathValidator.SanitizeFileName("   "));
    }

    [Fact]
    public void PathValidator_SanitizeFileName_PreservesValidName()
    {
        Assert.Equal("report.csv", PathValidator.SanitizeFileName("report.csv"));
    }

    [Fact]
    public void MediaExtensions_AudioExtensionToCodec_KeysAreLowercaseDotPrefixed()
    {
        // All keys must be dot-prefixed lowercase strings (e.g. ".mp3") so
        // case-insensitive lookups using Path.GetExtension() always match.
        foreach (var key in MediaExtensions.AudioExtensionToCodec.Keys)
        {
            Assert.True(key.StartsWith('.'), $"Key '{key}' is missing leading dot");
            Assert.True(key == key.ToLowerInvariant(), $"Key '{key}' is not lowercase");
        }
    }

    [Fact]
    public void MediaExtensions_AudioExtensionToCodec_ReturnsCorrectCodecs()
    {
        Assert.Equal("FLAC", MediaExtensions.AudioExtensionToCodec[".flac"]);
        Assert.Equal("MP3", MediaExtensions.AudioExtensionToCodec[".mp3"]);
        Assert.Equal("AAC", MediaExtensions.AudioExtensionToCodec[".aac"]);
        Assert.Equal("AAC", MediaExtensions.AudioExtensionToCodec[".m4a"]);
        Assert.Equal("Opus", MediaExtensions.AudioExtensionToCodec[".opus"]);
        Assert.Equal("Vorbis", MediaExtensions.AudioExtensionToCodec[".ogg"]);
        Assert.Equal("DSD", MediaExtensions.AudioExtensionToCodec[".dsf"]);
    }

    [Fact]
    public void MediaExtensions_AudioExtensionToCodec_IsCaseInsensitive()
    {
        Assert.Equal("FLAC", MediaExtensions.AudioExtensionToCodec[".FLAC"]);
        Assert.Equal("MP3", MediaExtensions.AudioExtensionToCodec[".Mp3"]);
    }

    [Fact]
    public void CalculateStatistics_BoxsetLibrary_ScannedButHealthChecksSkipped()
    {
        var boxsetPath = TestPath("config", "data", "collections");

        var boxsetFolder = new VirtualFolderInfo
        {
            Name = "Collections",
            CollectionType = CollectionTypeOptions.boxsets,
            Locations = [boxsetPath]
        };

        var moviePath = TestPath("media", "movies");
        var movieFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [moviePath]
        };

        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([boxsetFolder, movieFolder]);

        // Boxset folder contains a poster image but no video/subtitle - would normally trigger orphaned metadata
        var posterFile = new FileSystemMetadata
        {
            FullName = TestPath("config", "data", "collections", "poster.jpg"),
            Name = "poster.jpg",
            Length = 200_000,
            IsDirectory = false
        };
        _fileSystemMock.Setup(f => f.GetFiles(boxsetPath)).Returns([posterFile]);
        _fileSystemMock.Setup(f => f.GetDirectories(boxsetPath)).Returns([]);

        // Movie folder has a video without subtitles � should trigger health check warning
        var mkvFile = new FileSystemMetadata
        {
            FullName = TestPath("media", "movies", "Film.mkv"),
            Name = "Film.mkv",
            Length = 1_000_000,
            IsDirectory = false
        };
        _fileSystemMock.Setup(f => f.GetFiles(moviePath)).Returns([mkvFile]);
        _fileSystemMock.Setup(f => f.GetDirectories(moviePath)).Returns([]);

        var result = _service.CalculateStatistics();

        // Both libraries should be present in statistics
        Assert.Equal(2, result.Libraries.Count);
        Assert.Single(result.Movies);
        Assert.Single(result.Other); // boxsets land in Other

        // Boxset library: files are scanned (poster counted) but no health check flags
        var boxsetStats = result.Libraries.First(l => l.LibraryName == "Collections");
        Assert.Equal(1, boxsetStats.ImageFileCount);
        Assert.Equal(200_000, boxsetStats.ImageSize);
        Assert.Equal(0, boxsetStats.VideosWithoutSubtitles);
        Assert.Equal(0, boxsetStats.VideosWithoutImages);
        Assert.Equal(0, boxsetStats.VideosWithoutNfo);
        Assert.Equal(0, boxsetStats.OrphanedMetadataDirectories); // would be 1 without skipHealthChecks

        // Movie library: health checks still work normally
        var movieStats = result.Libraries.First(l => l.LibraryName == "Movies");
        Assert.Equal(1, movieStats.VideosWithoutSubtitles);
        Assert.Equal(1, movieStats.VideosWithoutImages);
        Assert.Equal(1, movieStats.VideosWithoutNfo);
    }

    [Fact]
    public void CalculateStatistics_MusicLibrary_HealthChecksSkipped()
    {
        var musicPath = TestPath("media", "music");

        var musicFolder = new VirtualFolderInfo
        {
            Name = "Music",
            CollectionType = CollectionTypeOptions.music,
            Locations = [musicPath]
        };

        var moviePath = TestPath("media", "movies");
        var movieFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [moviePath]
        };

        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([musicFolder, movieFolder]);

        // Music folder contains only an image (cover art) and NFO � would normally trigger orphaned metadata
        var coverFile = new FileSystemMetadata
        {
            FullName = TestPath("media", "music", "cover.jpg"),
            Name = "cover.jpg",
            Length = 150_000,
            IsDirectory = false
        };
        var nfoFile = new FileSystemMetadata
        {
            FullName = TestPath("media", "music", "artist.nfo"),
            Name = "artist.nfo",
            Length = 5_000,
            IsDirectory = false
        };
        _fileSystemMock.Setup(f => f.GetFiles(musicPath)).Returns([coverFile, nfoFile]);
        _fileSystemMock.Setup(f => f.GetDirectories(musicPath)).Returns([]);

        // Movie folder has a video without subtitles � should trigger health check warning
        var mkvFile = new FileSystemMetadata
        {
            FullName = TestPath("media", "movies", "Film.mkv"),
            Name = "Film.mkv",
            Length = 1_000_000,
            IsDirectory = false
        };
        _fileSystemMock.Setup(f => f.GetFiles(moviePath)).Returns([mkvFile]);
        _fileSystemMock.Setup(f => f.GetDirectories(moviePath)).Returns([]);

        var result = _service.CalculateStatistics();

        // Both libraries should be present
        Assert.Equal(2, result.Libraries.Count);
        Assert.Single(result.Music);
        Assert.Single(result.Movies);

        // Music library: files are scanned but no health check flags
        var musicStats = result.Libraries.First(l => l.LibraryName == "Music");
        Assert.Equal(1, musicStats.ImageFileCount);
        Assert.Equal(150_000, musicStats.ImageSize);
        Assert.Equal(1, musicStats.NfoFileCount);
        Assert.Equal(0, musicStats.VideosWithoutSubtitles);
        Assert.Equal(0, musicStats.VideosWithoutImages);
        Assert.Equal(0, musicStats.VideosWithoutNfo);
        Assert.Equal(0, musicStats.OrphanedMetadataDirectories); // would be 1 without skipHealthChecks
        Assert.Empty(musicStats.VideosWithoutSubtitlesPaths);
        Assert.Empty(musicStats.VideosWithoutImagesPaths);
        Assert.Empty(musicStats.VideosWithoutNfoPaths);
        Assert.Empty(musicStats.OrphanedMetadataDirectoriesPaths);

        // Movie library: health checks still work normally
        var movieStats = result.Libraries.First(l => l.LibraryName == "Movies");
        Assert.Equal(1, movieStats.VideosWithoutSubtitles);
        Assert.Equal(1, movieStats.VideosWithoutImages);
        Assert.Equal(1, movieStats.VideosWithoutNfo);
    }

    [Fact]
    public void CalculateStatistics_MusicLibrary_DoesNotPopulateVideoCodecs()
    {
        var musicPath = TestPath("media", "music");

        var musicFolder = new VirtualFolderInfo
        {
            Name = "Music",
            CollectionType = CollectionTypeOptions.music,
            Locations = [musicPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([musicFolder]);

        var flacFile = new FileSystemMetadata
        {
            FullName = TestPath("media", "music", "Song.flac"),
            Name = "Song.flac",
            Length = 30_000_000,
            IsDirectory = false
        };

        _fileSystemMock.Setup(f => f.GetFiles(musicPath)).Returns([flacFile]);
        _fileSystemMock.Setup(f => f.GetDirectories(musicPath)).Returns([]);

        var result = _service.CalculateStatistics();
        var musicStats = result.Music[0];

        // Music library should have MusicAudioCodecs but no VideoCodecs
        Assert.NotEmpty(musicStats.MusicAudioCodecs);
        Assert.Empty(musicStats.VideoCodecs);
        Assert.Empty(musicStats.VideoAudioCodecs);
        Assert.Empty(musicStats.Resolutions);
        Assert.Empty(musicStats.ContainerFormats);
    }

    [Fact]
    public void CalculateStatistics_MovieLibrary_DoesNotPopulateMusicAudioCodecsFromVideoFiles()
    {
        // Without Jellyfin metadata, video codec falls back to "Unknown" and
        // audio codec is "Unknown" (filtered out of VideoAudioCodecs).
        var moviePath = TestPath("media", "movies");

        var movieFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [moviePath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([movieFolder]);

        var mkvFile = new FileSystemMetadata
        {
            FullName = TestPath("media", "movies", "Film.1080p.x265.DTS.mkv"),
            Name = "Film.1080p.x265.DTS.mkv",
            Length = 2_000_000_000,
            IsDirectory = false
        };

        _fileSystemMock.Setup(f => f.GetFiles(moviePath)).Returns([mkvFile]);
        _fileSystemMock.Setup(f => f.GetDirectories(moviePath)).Returns([]);

        var result = _service.CalculateStatistics();
        var movieStats = result.Movies[0];

        // VideoCodecs populated (as "Unknown" without metadata)
        Assert.NotEmpty(movieStats.VideoCodecs);
        Assert.Contains("Unknown", movieStats.VideoCodecs.Keys);
        // VideoAudioCodecs empty (Unknown is filtered out)
        Assert.Empty(movieStats.VideoAudioCodecs);
        // MusicAudioCodecs should remain empty (video files don't go there)
        Assert.Empty(movieStats.MusicAudioCodecs);
    }

    [Fact]
    public void CalculateStatistics_MixedLibraries_CodecsSeparatedByType()
    {
        // Without Jellyfin metadata, video codecs/resolutions are "Unknown".
        // Separation between Video and Music codecs still works.
        var moviePath = TestPath("media", "movies");
        var musicPath = TestPath("media", "music");

        var movieFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [moviePath]
        };
        var musicFolder = new VirtualFolderInfo
        {
            Name = "Music",
            CollectionType = CollectionTypeOptions.music,
            Locations = [musicPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([movieFolder, musicFolder]);

        var videoFile = new FileSystemMetadata
        {
            FullName = TestPath("media", "movies", "Film.1080p.x264.mkv"),
            Name = "Film.1080p.x264.mkv",
            Length = 2_000_000_000,
            IsDirectory = false
        };
        var musicFile = new FileSystemMetadata
        {
            FullName = TestPath("media", "music", "Song.flac"),
            Name = "Song.flac",
            Length = 30_000_000,
            IsDirectory = false
        };

        _fileSystemMock.Setup(f => f.GetFiles(moviePath)).Returns([videoFile]);
        _fileSystemMock.Setup(f => f.GetDirectories(moviePath)).Returns([]);
        _fileSystemMock.Setup(f => f.GetFiles(musicPath)).Returns([musicFile]);
        _fileSystemMock.Setup(f => f.GetDirectories(musicPath)).Returns([]);

        var result = _service.CalculateStatistics();

        // Movie library should have video-related codecs (Unknown without metadata) and container
        var movieStats = result.Movies[0];
        Assert.Contains("Unknown", movieStats.VideoCodecs.Keys);
        Assert.Contains("Unknown", movieStats.Resolutions.Keys);
        Assert.Contains("MKV", movieStats.ContainerFormats.Keys);
        Assert.Empty(movieStats.MusicAudioCodecs);

        // Music library should have music audio codecs only
        var musicStats = result.Music[0];
        Assert.Contains("FLAC", musicStats.MusicAudioCodecs.Keys);
        Assert.Empty(musicStats.VideoCodecs);
        Assert.Empty(musicStats.Resolutions);
        Assert.Empty(musicStats.ContainerFormats);
    }

    [Fact]
    public void CalculateStatistics_AudioFileInMovieLibrary_GoesToMusicAudioCodecs()
    {
        // A soundtrack .mp3 in a movie library should be counted as MusicAudioCodecs
        // This verifies that audio files are always tracked in MusicAudioCodecs regardless of library type
        var moviePath = TestPath("media", "movies");

        var movieFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [moviePath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([movieFolder]);

        var videoFile = new FileSystemMetadata
        {
            FullName = TestPath("media", "movies", "Film.mkv"),
            Name = "Film.mkv",
            Length = 2_000_000_000,
            IsDirectory = false
        };
        var soundtrackFile = new FileSystemMetadata
        {
            FullName = TestPath("media", "movies", "theme.mp3"),
            Name = "theme.mp3",
            Length = 5_000_000,
            IsDirectory = false
        };

        _fileSystemMock.Setup(f => f.GetFiles(moviePath)).Returns([videoFile, soundtrackFile]);
        _fileSystemMock.Setup(f => f.GetDirectories(moviePath)).Returns([]);

        var result = _service.CalculateStatistics();
        var movieStats = result.Movies[0];

        // Audio file in movie library goes to MusicAudioCodecs (not VideoAudioCodecs)
        Assert.Contains("MP3", movieStats.MusicAudioCodecs.Keys);
        // But this library is classified as Movies, so the frontend should NOT
        // include it when aggregating MusicAudioCodecs (only Music libraries)
        Assert.Single(result.Movies);
        Assert.Empty(result.Music);
        Assert.Empty(result.TotalMusicAudioCodecs);
    }

    [Fact]
    public void CalculateStatistics_MusicVideoLibrary_ClassifiedAsMovies()
    {
        // musicvideos collection type is classified as Movies (isMovies)
        var mvPath = TestPath("media", "musicvideos");

        var mvFolder = new VirtualFolderInfo
        {
            Name = "Music Videos",
            CollectionType = CollectionTypeOptions.musicvideos,
            Locations = [mvPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([mvFolder]);

        var m4VFile = new FileSystemMetadata
        {
            FullName = TestPath("media", "musicvideos", "Artist - Song.m4v"),
            Name = "Artist - Song.m4v",
            Length = 100_000_000,
            IsDirectory = false
        };

        _fileSystemMock.Setup(f => f.GetFiles(mvPath)).Returns([m4VFile]);
        _fileSystemMock.Setup(f => f.GetDirectories(mvPath)).Returns([]);

        var result = _service.CalculateStatistics();

        // musicvideos library should be in Movies, not Music
        var movie = Assert.Single(result.Movies);
        Assert.Empty(result.Music);

        var stats = movie;
        Assert.Contains("M4V", stats.ContainerFormats.Keys);
    }

    [Fact]
    public void CalculateStatistics_MixedLibraries_AggregatedTotalsReflectAllLibraries()
    {
        // Verify that TotalContainerFormats aggregates from ALL libraries (including music if it has containers)
        // but TotalVideoCodecs only comes from libraries that have video files
        var moviePath = TestPath("media", "movies");
        var musicPath = TestPath("media", "music");

        var movieFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [moviePath]
        };
        var musicFolder = new VirtualFolderInfo
        {
            Name = "Music",
            CollectionType = CollectionTypeOptions.music,
            Locations = [musicPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([movieFolder, musicFolder]);

        var videoFile = new FileSystemMetadata
        {
            FullName = TestPath("media", "movies", "Film.mkv"),
            Name = "Film.mkv",
            Length = 2_000_000_000,
            IsDirectory = false
        };
        var musicFile = new FileSystemMetadata
        {
            FullName = TestPath("media", "music", "Song.flac"),
            Name = "Song.flac",
            Length = 30_000_000,
            IsDirectory = false
        };

        _fileSystemMock.Setup(f => f.GetFiles(moviePath)).Returns([videoFile]);
        _fileSystemMock.Setup(f => f.GetDirectories(moviePath)).Returns([]);
        _fileSystemMock.Setup(f => f.GetFiles(musicPath)).Returns([musicFile]);
        _fileSystemMock.Setup(f => f.GetDirectories(musicPath)).Returns([]);

        var result = _service.CalculateStatistics();

        // TotalVideoCodecs should only reflect movie libraries (music has no video codecs)
        Assert.Single(result.TotalVideoCodecs); // "Unknown" from Film.mkv
        // TotalMusicAudioCodecs should only reflect music libraries
        Assert.Single(result.TotalMusicAudioCodecs); // "FLAC" from Song.flac
        Assert.Contains("FLAC", result.TotalMusicAudioCodecs.Keys);

        // TotalContainerFormats aggregates from ALL libraries
        // Movie library has MKV, music library has no container formats (only video files tracked)
        Assert.Contains("MKV", result.TotalContainerFormats.Keys);
    }

    [Fact]
    public void CalculateStatistics_TrickplayGetFilesThrowsIoException_TreatsSizeAsZeroAndContinues()
    {
        var libraryPath = TestPath("media", "movies");
        var trickplayPath = TestPath("media", "movies", "Film.trickplay");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns([]);

        var trickplayDir = new FileSystemMetadata
        {
            FullName = trickplayPath,
            Name = "Film.trickplay",
            IsDirectory = true
        };
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([trickplayDir]);

        // A transient IO failure enumerating the trickplay folder must not abort the scan;
        // the folder is still counted, but its size contribution collapses to zero.
        _fileSystemMock.Setup(f => f.GetFiles(trickplayPath)).Throws(new IOException());

        var result = _service.CalculateStatistics();

        Assert.Equal(1, result.Libraries[0].TrickplayFolderCount);
        Assert.Equal(0, result.Libraries[0].TrickplaySize);
    }

    [Fact]
    public void CalculateStatistics_TrickplayGetDirectoriesThrowsUnauthorizedAccess_TreatsPartialSizeAndContinues()
    {
        var libraryPath = TestPath("media", "movies");
        var trickplayPath = TestPath("media", "movies", "Film.trickplay");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns([]);

        var trickplayDir = new FileSystemMetadata
        {
            FullName = trickplayPath,
            Name = "Film.trickplay",
            IsDirectory = true
        };
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([trickplayDir]);

        // Files enumerate fine (sized), but descending into subdirectories is denied.
        // The running total accumulated before the throw must be preserved, not discarded.
        var trickplayFile = new FileSystemMetadata
        {
            FullName = TestPath("media", "movies", "Film.trickplay", "001.jpg"),
            Name = "001.jpg",
            Length = 25_000,
            IsDirectory = false
        };
        _fileSystemMock.Setup(f => f.GetFiles(trickplayPath)).Returns([trickplayFile]);
        _fileSystemMock.Setup(f => f.GetDirectories(trickplayPath)).Throws(new UnauthorizedAccessException());

        var result = _service.CalculateStatistics();

        Assert.Equal(1, result.Libraries[0].TrickplayFolderCount);
        Assert.Equal(25_000, result.Libraries[0].TrickplaySize);
    }
}

/// <summary>
///     Tests for embedded subtitle detection in video files (e.g. MKV with built-in subtitle streams).
/// </summary>
public class EmbeddedSubtitleDetectionTests
{
    private readonly Mock<ILibraryManager> _libraryManagerMock;
    private readonly Mock<IFileSystem> _fileSystemMock;
    private readonly TestableMediaStatisticsService _service;

    public EmbeddedSubtitleDetectionTests()
    {
        _libraryManagerMock = new Mock<ILibraryManager>();
        _fileSystemMock = new Mock<IFileSystem>();
        var loggerMock = new Mock<ILogger<MediaStatisticsService>>();
        var configHelperMock = TestMockFactory.CreateCleanupConfigHelper();
        _service = new TestableMediaStatisticsService(
            _libraryManagerMock.Object, _fileSystemMock.Object, TestMockFactory.CreatePluginLogService(), loggerMock.Object, configHelperMock.Object);
    }

    private static string TestPath(params string[] segments)
        => Path.DirectorySeparatorChar + string.Join(Path.DirectorySeparatorChar, segments);

    [Fact]
    public void VideoWithEmbeddedSubtitles_NotCountedAsWithoutSubtitles()
    {
        var libraryPath = TestPath("media", "movies");
        var videoPath = TestPath("media", "movies", "Film.mkv");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var files = new[]
        {
            new FileSystemMetadata { FullName = videoPath, Name = "Film.mkv", Length = 1_000_000, IsDirectory = false },
            new FileSystemMetadata { FullName = TestPath("media", "movies", "poster.jpg"), Name = "poster.jpg", Length = 100_000, IsDirectory = false },
            new FileSystemMetadata { FullName = TestPath("media", "movies", "Film.nfo"), Name = "Film.nfo", Length = 5_000, IsDirectory = false },
        };

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns(files);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        // Mark this video as having embedded subtitles
        _service.SetHasEmbeddedSubtitles(videoPath, true);

        var result = _service.CalculateStatistics();
        var stats = result.Libraries[0];

        Assert.Equal(0, stats.VideosWithoutSubtitles);
        Assert.Empty(stats.VideosWithoutSubtitlesPaths);
    }

    [Fact]
    public void VideoWithoutAnySubtitles_StillCountedAsWithoutSubtitles()
    {
        var libraryPath = TestPath("media", "movies");
        var videoPath = TestPath("media", "movies", "Film.mkv");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var files = new[]
        {
            new FileSystemMetadata { FullName = videoPath, Name = "Film.mkv", Length = 1_000_000, IsDirectory = false },
            new FileSystemMetadata { FullName = TestPath("media", "movies", "poster.jpg"), Name = "poster.jpg", Length = 100_000, IsDirectory = false },
            new FileSystemMetadata { FullName = TestPath("media", "movies", "Film.nfo"), Name = "Film.nfo", Length = 5_000, IsDirectory = false },
        };

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns(files);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        // No embedded subtitles (default)

        var result = _service.CalculateStatistics();
        var stats = result.Libraries[0];

        Assert.Equal(1, stats.VideosWithoutSubtitles);
        Assert.Single(stats.VideosWithoutSubtitlesPaths);
        Assert.Contains(videoPath, stats.VideosWithoutSubtitlesPaths);
    }

    [Fact]
    public void VideoWithExternalSubtitles_NotCountedRegardlessOfEmbedded()
    {
        var libraryPath = TestPath("media", "movies");
        var videoPath = TestPath("media", "movies", "Film.mkv");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var files = new[]
        {
            new FileSystemMetadata { FullName = videoPath, Name = "Film.mkv", Length = 1_000_000, IsDirectory = false },
            new FileSystemMetadata { FullName = TestPath("media", "movies", "Film.srt"), Name = "Film.srt", Length = 50_000, IsDirectory = false },
            new FileSystemMetadata { FullName = TestPath("media", "movies", "poster.jpg"), Name = "poster.jpg", Length = 100_000, IsDirectory = false },
            new FileSystemMetadata { FullName = TestPath("media", "movies", "Film.nfo"), Name = "Film.nfo", Length = 5_000, IsDirectory = false },
        };

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns(files);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        // Not setting embedded subtitles � external .srt is enough

        var result = _service.CalculateStatistics();
        var stats = result.Libraries[0];

        Assert.Equal(0, stats.VideosWithoutSubtitles);
        Assert.Empty(stats.VideosWithoutSubtitlesPaths);
    }

    [Fact]
    public void MixedVideos_SomeWithEmbeddedSubtitles_OnlyMissingOnesCounted()
    {
        var libraryPath = TestPath("media", "movies");
        var video1Path = TestPath("media", "movies", "Film1.mkv");
        var video2Path = TestPath("media", "movies", "Film2.mkv");
        var video3Path = TestPath("media", "movies", "Film3.mp4");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var files = new[]
        {
            new FileSystemMetadata { FullName = video1Path, Name = "Film1.mkv", Length = 1_000_000, IsDirectory = false },
            new FileSystemMetadata { FullName = video2Path, Name = "Film2.mkv", Length = 2_000_000, IsDirectory = false },
            new FileSystemMetadata { FullName = video3Path, Name = "Film3.mp4", Length = 3_000_000, IsDirectory = false },
        };

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns(files);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        // Film1 has embedded subtitles, Film2 and Film3 do not
        _service.SetHasEmbeddedSubtitles(video1Path, true);

        var result = _service.CalculateStatistics();
        var stats = result.Libraries[0];

        Assert.Equal(2, stats.VideosWithoutSubtitles);
        Assert.Equal(2, stats.VideosWithoutSubtitlesPaths.Count);
        Assert.DoesNotContain(video1Path, stats.VideosWithoutSubtitlesPaths);
        Assert.Contains(video2Path, stats.VideosWithoutSubtitlesPaths);
        Assert.Contains(video3Path, stats.VideosWithoutSubtitlesPaths);
    }

    [Fact]
    public void AllVideosWithEmbeddedSubtitles_NoneCountedAsWithout()
    {
        var libraryPath = TestPath("media", "movies");
        var video1Path = TestPath("media", "movies", "Film1.mkv");
        var video2Path = TestPath("media", "movies", "Film2.mkv");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var files = new[]
        {
            new FileSystemMetadata { FullName = video1Path, Name = "Film1.mkv", Length = 1_000_000, IsDirectory = false },
            new FileSystemMetadata { FullName = video2Path, Name = "Film2.mkv", Length = 2_000_000, IsDirectory = false },
        };

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns(files);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        _service.SetHasEmbeddedSubtitles(video1Path, true);
        _service.SetHasEmbeddedSubtitles(video2Path, true);

        var result = _service.CalculateStatistics();
        var stats = result.Libraries[0];

        Assert.Equal(0, stats.VideosWithoutSubtitles);
        Assert.Empty(stats.VideosWithoutSubtitlesPaths);
    }

    [Fact]
    public void EmbeddedSubtitleCheck_AcrossSubdirectories_WorksCorrectly()
    {
        var libraryPath = TestPath("media", "movies");
        var subDirPath = TestPath("media", "movies", "SubFolder");
        var video1Path = TestPath("media", "movies", "Film1.mkv");
        var video2Path = TestPath("media", "movies", "SubFolder", "Film2.mkv");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        // Root: video without external subs
        var rootFiles = new[]
        {
            new FileSystemMetadata { FullName = video1Path, Name = "Film1.mkv", Length = 1_000_000, IsDirectory = false },
        };
        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns(rootFiles);

        var subDir = new FileSystemMetadata { FullName = subDirPath, Name = "SubFolder", IsDirectory = true };
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([subDir]);

        // Subdirectory: video without external subs
        var subFiles = new[]
        {
            new FileSystemMetadata { FullName = video2Path, Name = "Film2.mkv", Length = 2_000_000, IsDirectory = false },
        };
        _fileSystemMock.Setup(f => f.GetFiles(subDirPath)).Returns(subFiles);
        _fileSystemMock.Setup(f => f.GetDirectories(subDirPath)).Returns([]);

        // Film1 has embedded subtitles, Film2 does not
        _service.SetHasEmbeddedSubtitles(video1Path, true);

        var result = _service.CalculateStatistics();
        var stats = result.Libraries[0];

        Assert.Equal(1, stats.VideosWithoutSubtitles);
        Assert.Single(stats.VideosWithoutSubtitlesPaths);
        Assert.DoesNotContain(video1Path, stats.VideosWithoutSubtitlesPaths);
        Assert.Contains(video2Path, stats.VideosWithoutSubtitlesPaths);
    }

    [Fact]
    public void EmbeddedSubtitleCheck_SkippedForBoxsetLibraries()
    {
        var libraryPath = TestPath("media", "boxsets");
        var videoPath = TestPath("media", "boxsets", "Film.mkv");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Boxsets",
            CollectionType = CollectionTypeOptions.boxsets,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var files = new[]
        {
            new FileSystemMetadata { FullName = videoPath, Name = "Film.mkv", Length = 1_000_000, IsDirectory = false },
        };

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns(files);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        // No embedded subtitles set � but health checks are skipped for boxsets
        var result = _service.CalculateStatistics();
        var stats = result.Libraries[0];

        Assert.Equal(0, stats.VideosWithoutSubtitles);
        Assert.Empty(stats.VideosWithoutSubtitlesPaths);
    }

    [Fact]
    public void EmbeddedSubtitleCheck_SkippedForMusicLibraries()
    {
        var libraryPath = TestPath("media", "music");
        var videoPath = TestPath("media", "music", "MusicVideo.mkv");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Music",
            CollectionType = CollectionTypeOptions.music,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var files = new[]
        {
            new FileSystemMetadata { FullName = videoPath, Name = "MusicVideo.mkv", Length = 500_000, IsDirectory = false },
        };

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns(files);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        var result = _service.CalculateStatistics();
        var stats = result.Libraries[0];

        Assert.Equal(0, stats.VideosWithoutSubtitles);
        Assert.Empty(stats.VideosWithoutSubtitlesPaths);
    }

    /// <summary>
    ///     Testable subclass that overrides HasEmbeddedSubtitles and BuildItemLookup to allow controlling embedded subtitle detection and metadata lookup without Jellyfin's runtime infrastructure.
    /// </summary>
    private sealed class TestableMediaStatisticsService(
        ILibraryManager libraryManager,
        IFileSystem fileSystem,
        Jellyfin.Plugin.JellyfinHelper.Services.PluginLog.IPluginLogService pluginLog,
        ILogger<MediaStatisticsService> logger,
        ICleanupConfigHelper configHelper)
        : MediaStatisticsService(libraryManager, fileSystem, pluginLog, logger, configHelper)
    {
        private readonly Dictionary<string, bool> _embeddedSubtitles = new(StringComparer.OrdinalIgnoreCase);
        public void SetHasEmbeddedSubtitles(string filePath, bool value)
            => _embeddedSubtitles[filePath] = value;

        internal override bool HasEmbeddedSubtitles(string filePath, IReadOnlyList<MediaStream>? streams)
            => _embeddedSubtitles.TryGetValue(filePath, out var result) && result;

        internal override LibraryItemLookup BuildItemLookup()
            => new(new Dictionary<string, BaseItem>(StringComparer.OrdinalIgnoreCase), true);
    }
}

/// <summary>
///     Unit tests for the static classifier methods in MediaStatisticsService. These methods map raw MediaStream codec/resolution/range data into display labels.
/// </summary>
public class ClassifyMethodTests
{
    [Theory]
    [InlineData("hevc", "HEVC")]
    [InlineData("HEVC", "HEVC")]
    [InlineData("h265", "HEVC")]
    [InlineData("H.265", "HEVC")]
    [InlineData("h264", "H.264")]
    [InlineData("H.264", "H.264")]
    [InlineData("avc", "H.264")]
    [InlineData("AVC", "H.264")]
    [InlineData("av1", "AV1")]
    [InlineData("vp9", "VP9")]
    [InlineData("vp8", "VP8")]
    [InlineData("mpeg2video", "MPEG-2")]
    [InlineData("mpeg2", "MPEG-2")]
    [InlineData("mp2v", "MPEG-2")]
    [InlineData("mpeg4", "MPEG-4")]
    [InlineData("mpeg-4", "MPEG-4")]
    [InlineData("xvid", "XviD")]
    [InlineData("divx", "DivX")]
    [InlineData("vc1", "VC-1")]
    [InlineData("vc-1", "VC-1")]
    [InlineData("wmv3", "VC-1")]
    [InlineData("theora", "Theora")]
    public void ClassifyVideoCodec_KnownCodecs(string input, string expected)
    {
        Assert.Equal(expected, MediaStatisticsService.ClassifyVideoCodec(input));
    }

    [Theory]
    [InlineData(null, "Unknown")]
    [InlineData("", "Unknown")]
    public void ClassifyVideoCodec_NullOrEmpty_ReturnsUnknown(string? input, string expected)
    {
        Assert.Equal(expected, MediaStatisticsService.ClassifyVideoCodec(input));
    }

    [Fact]
    public void ClassifyVideoCodec_UnknownCodec_ReturnsUppercased()
    {
        Assert.Equal("SOMECODEC", MediaStatisticsService.ClassifyVideoCodec("somecodec"));
    }

    [Theory]
    [InlineData(7680, 4320, "8K")]
    [InlineData(8192, 4320, "8K")]
    [InlineData(3840, 2160, "4K")]
    [InlineData(4096, 2160, "4K")]
    [InlineData(3840, 1600, "4K")]    // 4K cinemascope, full 4K width with cropped height
    [InlineData(1920, 1080, "1080p")]
    [InlineData(1916, 1076, "1080p")] // Real encode a few pixels under nominal (mod-16 crop)
    [InlineData(1912, 1072, "1080p")] // Another common slightly-under 1080p encode
    [InlineData(1920, 800, "1080p")]  // 2.40:1 cinemascope 1080p master, full 1920 width
    [InlineData(1920, 1040, "1080p")] // 1.85:1 1080p master, slightly cropped height
    [InlineData(2560, 1080, "1080p")] // 21:9 ultra-wide FHD, 1080 lines
    [InlineData(2048, 858, "1080p")]  // DCI 2K, the cinema equivalent of 1080p
    [InlineData(1280, 720, "720p")]
    [InlineData(1276, 716, "720p")]   // Real 720p encode a few pixels under nominal
    [InlineData(1280, 536, "720p")]   // 2.39:1 720p master, full 1280 width
    [InlineData(720, 576, "576p")]
    [InlineData(720, 480, "480p")]
    [InlineData(640, 480, "480p")]
    [InlineData(320, 240, "SD")]
    public void ClassifyResolution_KnownResolutions(int width, int height, string expected)
    {
        Assert.Equal(expected, MediaStatisticsService.ClassifyResolution(width, height));
    }

    [Theory]
    [InlineData(null, null, "Unknown")]
    [InlineData(0, 0, "Unknown")]
    [InlineData(-1, 1080, "Unknown")]
    [InlineData(1920, 0, "Unknown")]
    [InlineData(1920, null, "Unknown")]
    public void ClassifyResolution_InvalidDimensions_ReturnsUnknown(int? width, int? height, string expected)
    {
        Assert.Equal(expected, MediaStatisticsService.ClassifyResolution(width, height));
    }

    [Theory]
    [InlineData(1080, 1920, "1080p")] // Portrait phone clip, short axis 1080 makes it 1080p
    [InlineData(1440, 1080, "1080p")] // Anamorphic, classified by the full 1080 short axis
    [InlineData(960, 720, "720p")]    // 4:3 at 720p, short axis 720
    [InlineData(576, 720, "576p")]    // Narrow portrait, short axis 576 is the class-defining edge
    public void ClassifyResolution_OrientationAndAnamorphic(int width, int height, string expected)
    {
        Assert.Equal(expected, MediaStatisticsService.ClassifyResolution(width, height));
    }

    // Stream bitrate (bps) is authoritative when present; file size and runtime are ignored.
    [Theory]
    [InlineData(1_500_000, "< 2 Mbps")]
    [InlineData(1_999_999, "< 2 Mbps")]
    [InlineData(2_000_000, "2–4 Mbps")]
    [InlineData(3_999_999, "2–4 Mbps")]
    [InlineData(4_000_000, "4–8 Mbps")]
    [InlineData(7_999_999, "4–8 Mbps")]
    [InlineData(8_000_000, "8–16 Mbps")]
    [InlineData(15_999_999, "8–16 Mbps")]
    [InlineData(16_000_000, "16–32 Mbps")]
    [InlineData(31_999_999, "16–32 Mbps")]
    [InlineData(32_000_000, "32–60 Mbps")]
    [InlineData(59_999_999, "32–60 Mbps")]
    [InlineData(60_000_000, "32–60 Mbps")]
    [InlineData(60_000_001, "> 60 Mbps")]
    [InlineData(80_000_000, "> 60 Mbps")]
    public void ClassifyBitrateTier_StreamBitrate_MapsToTier(int streamBitrate, string expected)
    {
        // File size and runtime must be ignored while a positive stream bitrate is present.
        Assert.Equal(expected, MediaStatisticsService.ClassifyBitrateTier(streamBitrate, 999_999_999L, 1L));
    }

    // When the stream bitrate is missing, the tier is estimated from size over runtime.
    // TimeSpan.TicksPerSecond is 10,000,000, so an 8s clip uses 80,000,000 ticks.
    [Theory]
    [InlineData(1_000_000L, 100_000_000L, "< 2 Mbps")]  // 1 MB over 10s = 0.8 Mbps
    [InlineData(5_000_000L, 80_000_000L, "4–8 Mbps")]  // 5 MB over 8s = 5 Mbps
    [InlineData(25_000_000L, 80_000_000L, "16–32 Mbps")] // 25 MB over 8s = 25 Mbps
    public void ClassifyBitrateTier_NullStream_EstimatesFromSizeAndRuntime(long fileSize, long runTimeTicks, string expected)
    {
        Assert.Equal(expected, MediaStatisticsService.ClassifyBitrateTier(null, fileSize, runTimeTicks));
    }

    // A zero or negative stream bitrate is not usable and must defer to the size/runtime estimate.
    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    [InlineData(-5_000_000)]
    public void ClassifyBitrateTier_NonPositiveStream_FallsBackToEstimate(int streamBitrate)
    {
        // 5 MB over 8s = 5 Mbps, proving the estimate ran instead of using the invalid stream value.
        Assert.Equal("4–8 Mbps", MediaStatisticsService.ClassifyBitrateTier(streamBitrate, 5_000_000L, 80_000_000L));
    }

    [Theory]
    [InlineData(null, 0L, null)]        // No stream bitrate, no size, no runtime
    [InlineData(0, 1_000_000L, 0L)]     // Zero stream bitrate and zero runtime cannot be estimated
    [InlineData(null, 0L, 80_000_000L)] // Runtime known but zero size yields no estimate
    [InlineData(null, 1_000_000L, null)] // Size known but no runtime yields no estimate
    public void ClassifyBitrateTier_NoUsableData_ReturnsUnknown(int? streamBitrate, long fileSize, long? runTimeTicks)
    {
        Assert.Equal("Unknown", MediaStatisticsService.ClassifyBitrateTier(streamBitrate, fileSize, runTimeTicks));
    }

    // Values sitting right on each class boundary, checked just above and just below, prove the
    // tiers partition every resolution with no gap and no overlap. The long-edge thresholds are
    // 6000 (8K), 3200 (4K), 1600 (1080p), 1120 (720p), 940 (576p), 720 (480p).
    [Theory]
    [InlineData(6000, 100, "8K")]     // Exactly on the 8K long-edge threshold
    [InlineData(5999, 100, "4K")]     // One below stays 4K
    [InlineData(3200, 100, "4K")]     // Exactly on the 4K long-edge threshold
    [InlineData(3199, 100, "1080p")]  // One below drops to 1080p
    [InlineData(1600, 100, "1080p")]  // Exactly on the 1080p long-edge threshold
    [InlineData(1599, 100, "720p")]   // One below drops to 720p
    [InlineData(1120, 100, "720p")]   // Exactly on the 720p long-edge threshold
    [InlineData(1119, 100, "576p")]   // One below drops to 576p
    [InlineData(940, 100, "576p")]    // Exactly on the 576p long-edge threshold
    [InlineData(939, 100, "480p")]    // One below drops to 480p
    [InlineData(720, 100, "480p")]    // Exactly on the 480p long-edge threshold
    [InlineData(719, 100, "SD")]      // One below is SD
    [InlineData(100, 100, "SD")]      // Tiny frame is SD
    public void ClassifyResolution_TierBoundaries_ArePartitionedWithoutGaps(int width, int height, string expected)
    {
        Assert.Equal(expected, MediaStatisticsService.ClassifyResolution(width, height));
    }

    [Fact]
    public void ClassifyResolution_AnyResolution_AlwaysYieldsAValidTier()
    {
        // No matter how exotic the resolution, classification must return one of the known tiers
        // and never an empty or null label. Sweep a dense grid of widths and heights, including
        // extreme aspect ratios and odd sizes, and assert every result is a real tier.
        var validTiers = new HashSet<string>(StringComparer.Ordinal)
        {
            "8K", "4K", "1080p", "720p", "576p", "480p", "SD"
        };

        for (var w = 16; w <= 8200; w += 37)
        {
            for (var h = 16; h <= 8200; h += 53)
            {
                var tier = MediaStatisticsService.ClassifyResolution(w, h);
                Assert.Contains(tier, validTiers);
            }
        }
    }

    [Fact]
    public void ClassifyResolution_IsMonotonic_ScalingUpNeverLowersTheTier()
    {
        // Correctness invariant: enlarging a frame on both axes can only keep or raise its tier,
        // never lower it. This guarantees the boundaries are ordered consistently for every input,
        // so an exotic resolution can never be ranked below a strictly smaller one.
        var order = new Dictionary<string, int>(StringComparer.Ordinal)
        {
            ["SD"] = 0, ["480p"] = 1, ["576p"] = 2, ["720p"] = 3, ["1080p"] = 4, ["4K"] = 5, ["8K"] = 6
        };

        for (var w = 32; w <= 7800; w += 91)
        {
            for (var h = 32; h <= 7800; h += 97)
            {
                var baseRank = order[MediaStatisticsService.ClassifyResolution(w, h)];
                var scaledRank = order[MediaStatisticsService.ClassifyResolution(w + 200, h + 200)];
                Assert.True(scaledRank >= baseRank,
                    $"Scaling {w}x{h} up lowered the tier from rank {baseRank} to {scaledRank}.");
            }
        }
    }

    [Theory]
    [InlineData(VideoRangeType.DOVI, VideoRange.Unknown, "Dolby Vision")]
    [InlineData(VideoRangeType.DOVIWithHDR10, VideoRange.Unknown, "Dolby Vision")]
    [InlineData(VideoRangeType.DOVIWithHDR10Plus, VideoRange.Unknown, "Dolby Vision")]
    [InlineData(VideoRangeType.DOVIWithHLG, VideoRange.Unknown, "Dolby Vision")]
    [InlineData(VideoRangeType.DOVIWithSDR, VideoRange.Unknown, "Dolby Vision")]
    [InlineData(VideoRangeType.HDR10Plus, VideoRange.Unknown, "HDR10+")]
    [InlineData(VideoRangeType.HDR10, VideoRange.Unknown, "HDR10")]
    [InlineData(VideoRangeType.HLG, VideoRange.Unknown, "HLG")]
    [InlineData(VideoRangeType.SDR, VideoRange.Unknown, "SDR")]
    public void ClassifyDynamicRange_FromVideoRangeType(VideoRangeType rangeType, VideoRange range, string expected)
    {
        Assert.Equal(expected, MediaStatisticsService.ClassifyDynamicRange(rangeType, range));
    }

    [Theory]
    [InlineData(VideoRange.HDR, "HDR")]
    [InlineData(VideoRange.SDR, "SDR")]
    [InlineData(VideoRange.Unknown, "Unknown")]
    public void ClassifyDynamicRange_FallbackToVideoRange(VideoRange range, string expected)
    {
        // When VideoRangeType is Unknown, falls back to VideoRange
        Assert.Equal(expected, MediaStatisticsService.ClassifyDynamicRange(VideoRangeType.Unknown, range));
    }

    [Fact]
    public void ClassifyDynamicRange_NullStream_ReturnsUnknown()
    {
        Assert.Equal("Unknown", MediaStatisticsService.ClassifyDynamicRange(null));
    }

    [Theory]
    [InlineData("truehd", null, "TrueHD")]
    [InlineData("truehd", "Atmos", "TrueHD Atmos")]
    [InlineData("truehd", "atmos", "TrueHD Atmos")]
    [InlineData("eac3", null, "EAC3")]
    [InlineData("eac3", "Atmos", "EAC3 Atmos")]
    [InlineData("eac3", "JOC", "EAC3 Atmos")]
    [InlineData("e-ac-3", null, "EAC3")]
    [InlineData("e-ac-3", "Atmos", "EAC3 Atmos")]
    [InlineData("ac3", null, "AC3")]
    [InlineData("a_ac3", null, "AC3")]
    [InlineData("dts", null, "DTS")]
    [InlineData("dts", "DTS-HD MA", "DTS-HD MA")]
    [InlineData("dts", "MA", "DTS-HD MA")]
    [InlineData("dts", "DTS:X", "DTS:X")]
    [InlineData("dts", "DTS-X", "DTS:X")]
    [InlineData("dts", "DTS-HD HRA", "DTS-HD HRA")]
    [InlineData("dts", "HRA", "DTS-HD HRA")]
    [InlineData("dts", "DTS-ES", "DTS-ES")]
    [InlineData("dts", "ES", "DTS-ES")]
    [InlineData("aac", null, "AAC")]
    [InlineData("aac", "LC", "AAC-LC")]
    [InlineData("aac", "AAC-LC", "AAC-LC")]
    [InlineData("aac", "AAC LC", "AAC-LC")]
    [InlineData("aac", "HE-AAC", "HE-AAC")]
    [InlineData("aac", "HE_AAC", "HE-AAC")]
    [InlineData("aac", "HE AAC", "HE-AAC")]
    [InlineData("mp4a", null, "AAC")]
    [InlineData("flac", null, "FLAC")]
    [InlineData("mp3", null, "MP3")]
    [InlineData("mp2", null, "MP2")]
    [InlineData("opus", null, "Opus")]
    [InlineData("vorbis", null, "Vorbis")]
    [InlineData("pcm_s16le", null, "PCM")]
    [InlineData("pcm_s24le", null, "PCM")]
    [InlineData("pcm_s32le", null, "PCM")]
    [InlineData("pcm_f32le", null, "PCM")]
    [InlineData("pcm", null, "PCM")]
    [InlineData("lpcm", null, "PCM")]
    [InlineData("alac", null, "ALAC")]
    [InlineData("wmav2", null, "WMA")]
    [InlineData("wmapro", null, "WMA")]
    [InlineData("wma", null, "WMA")]
    [InlineData("wav", null, "WAV")]
    public void ClassifyAudioCodec_KnownCodecs(string? codec, string? profile, string expected)
    {
        Assert.Equal(expected, MediaStatisticsService.ClassifyAudioCodec(codec, profile));
    }

    [Theory]
    [InlineData(null, null, "Unknown")]
    [InlineData("", null, "Unknown")]
    public void ClassifyAudioCodec_NullOrEmpty_ReturnsUnknown(string? codec, string? profile, string expected)
    {
        Assert.Equal(expected, MediaStatisticsService.ClassifyAudioCodec(codec, profile));
    }

    [Fact]
    public void ClassifyAudioCodec_UnknownCodec_ReturnsUppercased()
    {
        Assert.Equal("SOMEAUDIO", MediaStatisticsService.ClassifyAudioCodec("someaudio", null));
    }
}

/// <summary>
///     Integration tests that verify video and music metadata extraction from Jellyfin MediaStream data, using a testable subclass with pre-populated item lookups.
/// </summary>
public class MetadataExtractionTests
{
    private readonly Mock<ILibraryManager> _libraryManagerMock;
    private readonly Mock<IFileSystem> _fileSystemMock;
    private readonly TestableMetadataService _service;

    public MetadataExtractionTests()
    {
        _libraryManagerMock = new Mock<ILibraryManager>();
        _fileSystemMock = new Mock<IFileSystem>();
        var loggerMock = new Mock<ILogger<MediaStatisticsService>>();
        var configHelperMock = TestMockFactory.CreateCleanupConfigHelper();
        _service = new TestableMetadataService(
            _libraryManagerMock.Object,
            _fileSystemMock.Object,
            TestMockFactory.CreatePluginLogService(),
            loggerMock.Object,
            configHelperMock.Object);
    }

    private static string TestPath(params string[] segments)
        => Path.DirectorySeparatorChar + string.Join(Path.DirectorySeparatorChar, segments);

    [Fact]
    public void VideoWithMetadata_ExtractsCodecResolutionDynamicRange()
    {
        var libraryPath = TestPath("media", "movies");
        var videoPath = TestPath("media", "movies", "Film.mkv");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var videoFile = new FileSystemMetadata
        {
            FullName = videoPath,
            Name = "Film.mkv",
            Length = 5_000_000_000,
            IsDirectory = false
        };

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns([videoFile]);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        // Set up a mock BaseItem with MediaStreams
        var mockItem = new Mock<BaseItem>();
        mockItem.Object.Path = videoPath;
        mockItem.Setup(i => i.GetMediaStreams()).Returns(
        [
            new MediaStream { Type = MediaStreamType.Video, Codec = "hevc", Width = 3840, Height = 2160 },
            new MediaStream
            {
                Type = MediaStreamType.Audio,
                Codec = "truehd",
                Profile = "Atmos"
            }
        ]);

        _service.SetItemLookup(videoPath, mockItem.Object);

        var result = _service.CalculateStatistics();
        var stats = result.Libraries[0];

        // Video codec
        Assert.Contains("HEVC", stats.VideoCodecs.Keys);
        Assert.Equal(1, stats.VideoCodecs["HEVC"]);

        // Resolution
        Assert.Contains("4K", stats.Resolutions.Keys);
        Assert.Equal(1, stats.Resolutions["4K"]);

        // Dynamic range
        // VideoRangeType is read-only on MediaStream; default maps to SDR
        Assert.Contains("SDR", stats.DynamicRanges.Keys);
        Assert.Equal(1, stats.DynamicRanges["SDR"]);

        // Audio codec from video
        Assert.Contains("TrueHD Atmos", stats.VideoAudioCodecs.Keys);
        Assert.Equal(1, stats.VideoAudioCodecs["TrueHD Atmos"]);

        // Container format from extension
        Assert.Contains("MKV", stats.ContainerFormats.Keys);
    }

    [Fact]
    public void VideoMetadata_DefaultsToSdr_WhenRangeTypeIsUnavailable()
    {
        var libraryPath = TestPath("media", "movies");
        var videoPath = TestPath("media", "movies", "DoVi.mkv");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var videoFile = new FileSystemMetadata
        {
            FullName = videoPath,
            Name = "DoVi.mkv",
            Length = 8_000_000_000,
            IsDirectory = false
        };

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns([videoFile]);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        var mockItem = new Mock<BaseItem>();
        mockItem.Object.Path = videoPath;
        mockItem.Setup(i => i.GetMediaStreams()).Returns(
        [
            new MediaStream { Type = MediaStreamType.Video, Codec = "hevc", Width = 3840, Height = 2160 },
            new MediaStream
            {
                Type = MediaStreamType.Audio,
                Codec = "eac3",
                Profile = "Atmos"
            }
        ]);

        _service.SetItemLookup(videoPath, mockItem.Object);

        var result = _service.CalculateStatistics();
        var stats = result.Libraries[0];

        // VideoRangeType is read-only; default maps to SDR (DoVi classification tested via ClassifyDynamicRange unit tests)
        Assert.Contains("SDR", stats.DynamicRanges.Keys);
        Assert.Contains("EAC3 Atmos", stats.VideoAudioCodecs.Keys);
    }

    [Fact]
    public void VideoWithoutMetadata_FallsBackToUnknown()
    {
        var libraryPath = TestPath("media", "movies");
        var videoPath = TestPath("media", "movies", "Film.mkv");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var videoFile = new FileSystemMetadata
        {
            FullName = videoPath,
            Name = "Film.mkv",
            Length = 1_000_000,
            IsDirectory = false
        };

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns([videoFile]);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        // No item in lookup -> falls back to Unknown
        var result = _service.CalculateStatistics();
        var stats = result.Libraries[0];

        Assert.Contains("Unknown", stats.VideoCodecs.Keys);
        Assert.Contains("Unknown", stats.Resolutions.Keys);
        Assert.Contains("Unknown", stats.DynamicRanges.Keys);
        // With no video stream there are no real dimensions to record.
        Assert.Empty(stats.ResolutionDimensions);
        // Audio codec "Unknown" is filtered out
        Assert.Empty(stats.VideoAudioCodecs);
    }

    [Fact]
    public void MusicFileWithMetadata_ExtractsAudioCodec()
    {
        var libraryPath = TestPath("media", "music");
        var musicPath = TestPath("media", "music", "Song.flac");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Music",
            CollectionType = CollectionTypeOptions.music,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var musicFile = new FileSystemMetadata
        {
            FullName = musicPath,
            Name = "Song.flac",
            Length = 30_000_000,
            IsDirectory = false
        };

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns([musicFile]);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        var mockItem = new Mock<BaseItem>();
        mockItem.Object.Path = musicPath;
        mockItem.Setup(i => i.GetMediaStreams()).Returns(
        [
            new MediaStream
            {
                Type = MediaStreamType.Audio,
                Codec = "flac"
            }
        ]);

        _service.SetItemLookup(musicPath, mockItem.Object);

        var result = _service.CalculateStatistics();
        var stats = result.Libraries[0];

        Assert.Contains("FLAC", stats.MusicAudioCodecs.Keys);
        Assert.Equal(1, stats.MusicAudioCodecs["FLAC"]);
    }

    [Fact]
    public void MusicFileWithoutMetadata_FallsBackToExtensionMapping()
    {
        var libraryPath = TestPath("media", "music");
        var musicPath = TestPath("media", "music", "Song.flac");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Music",
            CollectionType = CollectionTypeOptions.music,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var musicFile = new FileSystemMetadata
        {
            FullName = musicPath,
            Name = "Song.flac",
            Length = 30_000_000,
            IsDirectory = false
        };

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns([musicFile]);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        // No item in lookup -> falls back to extension mapping
        var result = _service.CalculateStatistics();
        var stats = result.Libraries[0];

        Assert.Contains("FLAC", stats.MusicAudioCodecs.Keys);
    }

    [Fact]
    public void MultipleVideos_DifferentCodecs_AllTrackedCorrectly()
    {
        var libraryPath = TestPath("media", "movies");
        var hevcPath = TestPath("media", "movies", "Film1.mkv");
        var h264Path = TestPath("media", "movies", "Film2.mp4");
        var av1Path = TestPath("media", "movies", "Film3.mkv");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var files = new[]
        {
            new FileSystemMetadata { FullName = hevcPath, Name = "Film1.mkv", Length = 5_000_000_000, IsDirectory = false },
            new FileSystemMetadata { FullName = h264Path, Name = "Film2.mp4", Length = 2_000_000_000, IsDirectory = false },
            new FileSystemMetadata { FullName = av1Path, Name = "Film3.mkv", Length = 3_000_000_000, IsDirectory = false },
        };

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns(files);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        // HEVC 4K HDR10
        var mockItem1 = new Mock<BaseItem>();
        mockItem1.Object.Path = hevcPath;
        mockItem1.Setup(i => i.GetMediaStreams()).Returns(
        [
            new MediaStream { Type = MediaStreamType.Video, Codec = "hevc", Width = 3840, Height = 2160, BitRate = 25_000_000 },
            new MediaStream { Type = MediaStreamType.Audio, Codec = "dts", Profile = "DTS-HD MA" }
        ]);

        // H.264 1080p SDR
        var mockItem2 = new Mock<BaseItem>();
        mockItem2.Object.Path = h264Path;
        mockItem2.Setup(i => i.GetMediaStreams()).Returns(
        [
            new MediaStream { Type = MediaStreamType.Video, Codec = "h264", Width = 1920, Height = 1080, BitRate = 8_000_000 },
            new MediaStream { Type = MediaStreamType.Audio, Codec = "aac", Profile = "LC" }
        ]);

        // AV1 4K Dolby Vision use 3 Mbps to land in a distinct 2–4 tier
        var mockItem3 = new Mock<BaseItem>();
        mockItem3.Object.Path = av1Path;
        mockItem3.Setup(i => i.GetMediaStreams()).Returns(
        [
            new MediaStream { Type = MediaStreamType.Video, Codec = "av1", Width = 3840, Height = 2160, BitRate = 3_000_000 },
            new MediaStream { Type = MediaStreamType.Audio, Codec = "truehd", Profile = "Atmos" }
        ]);

        _service.SetItemLookup(hevcPath, mockItem1.Object);
        _service.SetItemLookup(h264Path, mockItem2.Object);
        _service.SetItemLookup(av1Path, mockItem3.Object);

        var result = _service.CalculateStatistics();
        var stats = result.Libraries[0];

        // Video codecs
        Assert.Equal(1, stats.VideoCodecs["HEVC"]);
        Assert.Equal(1, stats.VideoCodecs["H.264"]);
        Assert.Equal(1, stats.VideoCodecs["AV1"]);

        // Resolutions
        Assert.Equal(2, stats.Resolutions["4K"]);
        Assert.Equal(1, stats.Resolutions["1080p"]);

        // Real pixel dimensions recorded per file for the resolution drill-down
        Assert.Equal("3840x2160", stats.ResolutionDimensions[hevcPath]);
        Assert.Equal("1920x1080", stats.ResolutionDimensions[h264Path]);
        Assert.Equal("3840x2160", stats.ResolutionDimensions[av1Path]);

        // Dynamic ranges , VideoRangeType is read-only on MediaStream, so all default to SDR
        // (specific DynamicRange classification is covered by ClassifyDynamicRange unit tests)
        Assert.Equal(3, stats.DynamicRanges["SDR"]);

        // Audio codecs
        Assert.Equal(1, stats.VideoAudioCodecs["DTS-HD MA"]);
        Assert.Equal(1, stats.VideoAudioCodecs["AAC-LC"]);
        Assert.Equal(1, stats.VideoAudioCodecs["TrueHD Atmos"]);

        // Container formats
        Assert.Equal(2, stats.ContainerFormats["MKV"]);
        Assert.Equal(1, stats.ContainerFormats["MP4"]);

        // Sizes tracked correctly
        Assert.Equal(5_000_000_000, stats.VideoCodecSizes["HEVC"]);
        Assert.Equal(2_000_000_000, stats.VideoCodecSizes["H.264"]);
        Assert.Equal(3_000_000_000, stats.VideoCodecSizes["AV1"]);

        // Bitrate tiers from the measured video-stream bitrate (25 / 8 / 3 Mbps)
        Assert.Equal(1, stats.VideoBitrateTiers["16–32 Mbps"]);
        Assert.Equal(1, stats.VideoBitrateTiers["8–16 Mbps"]);
        Assert.Equal(1, stats.VideoBitrateTiers["2–4 Mbps"]);
        Assert.Equal(5_000_000_000, stats.VideoBitrateTierSizes["16–32 Mbps"]);
    }

    [Fact]
    public void CalculateStatistics_CinemascopeFile_ClassifiesAs1080pAndKeepsRealDimensions()
    {
        var libraryPath = TestPath("media", "movies");
        var scopePath = TestPath("media", "movies", "Scope.mkv");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns(
        [
            new FileSystemMetadata { FullName = scopePath, Name = "Scope.mkv", Length = 4_000_000_000, IsDirectory = false }
        ]);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        var mockItem = new Mock<BaseItem>();
        mockItem.Object.Path = scopePath;
        mockItem.Setup(i => i.GetMediaStreams()).Returns(
        [
            new MediaStream { Type = MediaStreamType.Video, Codec = "hevc", Width = 1920, Height = 800 }
        ]);
        _service.SetItemLookup(scopePath, mockItem.Object);

        var stats = _service.CalculateStatistics().Libraries[0];

        // A 2.40:1 cinemascope frame is a cropped 1080p master, not 720p.
        Assert.Equal(1, stats.Resolutions["1080p"]);
        Assert.False(stats.Resolutions.ContainsKey("720p"));
        Assert.Contains(scopePath, stats.ResolutionPaths["1080p"]);
        Assert.Equal("1920x800", stats.ResolutionDimensions[scopePath]);
    }

    [Fact]
    public void CalculateStatistics_VideoStreamMissingHeight_RecordsNoDimensions()
    {
        var libraryPath = TestPath("media", "movies");
        var partialPath = TestPath("media", "movies", "Partial.mkv");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns(
        [
            new FileSystemMetadata { FullName = partialPath, Name = "Partial.mkv", Length = 1_000_000, IsDirectory = false }
        ]);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        var mockItem = new Mock<BaseItem>();
        mockItem.Object.Path = partialPath;
        mockItem.Setup(i => i.GetMediaStreams()).Returns(
        [
            new MediaStream { Type = MediaStreamType.Video, Codec = "hevc", Width = 1920 }
        ]);
        _service.SetItemLookup(partialPath, mockItem.Object);

        var stats = _service.CalculateStatistics().Libraries[0];

        // Only one axis is known, so there is no complete dimension pair to record.
        Assert.Empty(stats.ResolutionDimensions);
    }

    [Fact]
    public void CalculateStatistics_VideoMetadata_TracksDynamicRangePaths()
    {
        var libraryPath = TestPath("media", "movies");
        var hevcPath = TestPath("media", "movies", "HDR.mkv");
        var sdrPath = TestPath("media", "movies", "SDR.mkv");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var files = new[]
        {
            new FileSystemMetadata { FullName = hevcPath, Name = "HDR.mkv", Length = 5_000_000_000, IsDirectory = false },
            new FileSystemMetadata { FullName = sdrPath, Name = "SDR.mkv", Length = 2_000_000_000, IsDirectory = false }
        };
        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns(files);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        var mockItem1 = new Mock<BaseItem>();
        mockItem1.Object.Path = hevcPath;
        mockItem1.Setup(i => i.GetMediaStreams()).Returns(
        [
            new MediaStream { Type = MediaStreamType.Video, Codec = "hevc", Width = 3840, Height = 2160 },
            new MediaStream { Type = MediaStreamType.Audio, Codec = "truehd" }
        ]);

        var mockItem2 = new Mock<BaseItem>();
        mockItem2.Object.Path = sdrPath;
        mockItem2.Setup(i => i.GetMediaStreams()).Returns(
        [
            new MediaStream { Type = MediaStreamType.Video, Codec = "h264", Width = 1920, Height = 1080 },
            new MediaStream { Type = MediaStreamType.Audio, Codec = "aac" }
        ]);

        _service.SetItemLookup(hevcPath, mockItem1.Object);
        _service.SetItemLookup(sdrPath, mockItem2.Object);

        var result = _service.CalculateStatistics();
        var stats = result.Libraries[0];

        // DynamicRangePaths should be populated (VideoRangeType defaults to SDR on MediaStream)
        Assert.True(stats.DynamicRangePaths.TryGetValue("SDR", out var sdrPaths));
        Assert.Contains(hevcPath, sdrPaths);
        Assert.Contains(sdrPath, sdrPaths);

        // DynamicRangeSizes should be tracked
        Assert.Equal(7_000_000_000, stats.DynamicRangeSizes["SDR"]);
    }

    [Fact]
    public void BuildItemLookup_WhenGetItemListThrows_ReturnsEmptyDictionary()
    {
        _libraryManagerMock.Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Throws(new InvalidOperationException("Database unavailable"));

        // BuildItemLookup is internal virtual - call it directly on the base service
        var baseService = new MediaStatisticsService(
            _libraryManagerMock.Object,
            _fileSystemMock.Object,
            TestMockFactory.CreatePluginLogService(),
            TestMockFactory.CreateLogger<MediaStatisticsService>().Object,
            TestMockFactory.CreateCleanupConfigHelper().Object);

        var lookup = baseService.BuildItemLookup();

        Assert.False(lookup.IsComplete);
        Assert.Empty(lookup.Items);
    }

    [Fact]
    public void CalculateStatistics_WhenGetMediaStreamsThrows_FallsBackToUnknown()
    {
        var libraryPath = TestPath("media", "movies");
        var filePath = TestPath("media", "movies", "Broken.mkv");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var file = new FileSystemMetadata
        {
            FullName = filePath,
            Name = "Broken.mkv",
            Length = 1_000_000_000,
            IsDirectory = false
        };
        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns([file]);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        // Item exists but GetMediaStreams throws
        var mockItem = new Mock<BaseItem>();
        mockItem.Object.Path = filePath;
        mockItem.Setup(i => i.GetMediaStreams()).Throws(new IOException("Corrupt media"));

        _service.SetItemLookup(filePath, mockItem.Object);

        var result = _service.CalculateStatistics();
        var stats = result.Libraries[0];

        // Should fall back to "Unknown" for all metadata fields
        Assert.Equal(1, stats.VideoCodecs["Unknown"]);
        Assert.Equal(1, stats.Resolutions["Unknown"]);
        Assert.Equal(1, stats.DynamicRanges["Unknown"]);
        // No stream bitrate and no mocked runtime -> the bitrate tier is also Unknown
        Assert.Equal(1, stats.VideoBitrateTiers["Unknown"]);
        // Audio codec "Unknown" is NOT tracked in VideoAudioCodecs (by design)
        Assert.Empty(stats.VideoAudioCodecs);

        // Container format still works (from file extension, not streams)
        Assert.Equal(1, stats.ContainerFormats["MKV"]);
    }

    [Fact]
    public void CalculateStatistics_VideoNotInLookup_FallsBackToFindByPath()
    {
        var libraryPath = TestPath("media", "movies");
        var filePath = TestPath("media", "movies", "NewFilm.mkv");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var file = new FileSystemMetadata
        {
            FullName = filePath,
            Name = "NewFilm.mkv",
            Length = 2_000_000_000,
            IsDirectory = false
        };
        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns([file]);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        // Item is NOT added to the lookup (no SetItemLookup call).
        // Instead, set up FindByPath to return the item as a fallback.
        var mockItem = new Mock<BaseItem>();
        mockItem.Object.Path = filePath;
        mockItem.Setup(i => i.GetMediaStreams()).Returns(
        [
            new MediaStream { Type = MediaStreamType.Video, Codec = "hevc", Width = 3840, Height = 2160 },
            new MediaStream { Type = MediaStreamType.Audio, Codec = "truehd", Profile = "Dolby TrueHD + Atmos" }
        ]);

        _libraryManagerMock.Setup(m => m.FindByPath(filePath, false)).Returns(mockItem.Object);

        var result = _service.CalculateStatistics();
        var stats = result.Libraries[0];

        // Metadata should be resolved via FindByPath fallback
        Assert.Equal(1, stats.VideoCodecs["HEVC"]);
        Assert.Equal(1, stats.Resolutions["4K"]);
        // VideoRangeType is read-only on MediaStream; default maps to SDR
        Assert.Equal(1, stats.DynamicRanges["SDR"]);
        Assert.Equal(1, stats.VideoAudioCodecs["TrueHD Atmos"]);
    }

    [Fact]
    public void CalculateStatistics_VideoNotInLookup_FindByPathReturnsNull_FallsBackToUnknown()
    {
        var libraryPath = TestPath("media", "movies");
        var filePath = TestPath("media", "movies", "Unscanned.mkv");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var file = new FileSystemMetadata
        {
            FullName = filePath,
            Name = "Unscanned.mkv",
            Length = 1_000_000_000,
            IsDirectory = false
        };
        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns([file]);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        // Neither lookup nor FindByPath knows about this file
        _libraryManagerMock.Setup(m => m.FindByPath(filePath, false)).Returns((BaseItem?)null);

        var result = _service.CalculateStatistics();
        var stats = result.Libraries[0];

        Assert.Equal(1, stats.VideoCodecs["Unknown"]);
        Assert.Equal(1, stats.Resolutions["Unknown"]);
        Assert.Equal(1, stats.DynamicRanges["Unknown"]);
        Assert.Empty(stats.VideoAudioCodecs);

        // Container format still works (from file extension)
        Assert.Equal(1, stats.ContainerFormats["MKV"]);
    }

    [Fact]
    public void CalculateStatistics_VideoNotInLookup_FindByPathThrows_FallsBackToUnknown()
    {
        var libraryPath = TestPath("media", "movies");
        var filePath = TestPath("media", "movies", "ErrorFile.mkv");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Movies",
            CollectionType = CollectionTypeOptions.movies,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var file = new FileSystemMetadata
        {
            FullName = filePath,
            Name = "ErrorFile.mkv",
            Length = 500_000_000,
            IsDirectory = false
        };
        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns([file]);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        // FindByPath throws an exception
        _libraryManagerMock.Setup(m => m.FindByPath(filePath, false))
            .Throws(new InvalidOperationException("Database error"));

        var result = _service.CalculateStatistics();
        var stats = result.Libraries[0];

        Assert.Equal(1, stats.VideoCodecs["Unknown"]);
        Assert.Equal(1, stats.Resolutions["Unknown"]);
        Assert.Equal(1, stats.DynamicRanges["Unknown"]);
        Assert.Empty(stats.VideoAudioCodecs);
        Assert.Equal(1, stats.ContainerFormats["MKV"]);
    }

    [Fact]
    public void CalculateStatistics_MusicNotInLookup_FallsBackToFindByPath()
    {
        var libraryPath = TestPath("media", "music");
        var filePath = TestPath("media", "music", "NewSong.flac");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Music",
            CollectionType = CollectionTypeOptions.music,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var file = new FileSystemMetadata
        {
            FullName = filePath,
            Name = "NewSong.flac",
            Length = 40_000_000,
            IsDirectory = false
        };
        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns([file]);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        // Not in lookup; FindByPath returns item with Opus codec (different from extension)
        var mockItem = new Mock<BaseItem>();
        mockItem.Object.Path = filePath;
        mockItem.Setup(i => i.GetMediaStreams()).Returns(
        [
            new MediaStream { Type = MediaStreamType.Audio, Codec = "opus" }
        ]);

        _libraryManagerMock.Setup(m => m.FindByPath(filePath, false)).Returns(mockItem.Object);

        var result = _service.CalculateStatistics();
        var stats = result.Libraries[0];

        // Codec from Jellyfin streams via FindByPath fallback (opus, NOT flac from extension)
        Assert.Equal(1, stats.MusicAudioCodecs["Opus"]);
        Assert.Equal(40_000_000, stats.MusicAudioCodecSizes["Opus"]);
    }

    [Fact]
    public void CalculateStatistics_MusicNotInLookup_FindByPathReturnsNull_FallsBackToExtension()
    {
        var libraryPath = TestPath("media", "music");
        var filePath = TestPath("media", "music", "Unknown.flac");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Music",
            CollectionType = CollectionTypeOptions.music,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var file = new FileSystemMetadata
        {
            FullName = filePath,
            Name = "Unknown.flac",
            Length = 25_000_000,
            IsDirectory = false
        };
        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns([file]);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        // Neither lookup nor FindByPath knows about this file
        _libraryManagerMock.Setup(m => m.FindByPath(filePath, false)).Returns((BaseItem?)null);

        var result = _service.CalculateStatistics();
        var stats = result.Libraries[0];

        // Falls back to extension-based mapping: .flac -> FLAC
        Assert.Equal(1, stats.MusicAudioCodecs["FLAC"]);
        Assert.Equal(25_000_000, stats.MusicAudioCodecSizes["FLAC"]);
    }

    [Fact]
    public void CalculateStatistics_MusicItemFoundButNoAudioStream_FallsBackToExtension()
    {
        var libraryPath = TestPath("media", "music");
        var filePath = TestPath("media", "music", "NoStreams.mp3");

        var virtualFolder = new VirtualFolderInfo
        {
            Name = "Music",
            CollectionType = CollectionTypeOptions.music,
            Locations = [libraryPath]
        };
        _libraryManagerMock.Setup(m => m.GetVirtualFolders()).Returns([virtualFolder]);

        var file = new FileSystemMetadata
        {
            FullName = filePath,
            Name = "NoStreams.mp3",
            Length = 5_000_000,
            IsDirectory = false
        };
        _fileSystemMock.Setup(f => f.GetFiles(libraryPath)).Returns([file]);
        _fileSystemMock.Setup(f => f.GetDirectories(libraryPath)).Returns([]);

        // Item found in lookup but has no audio streams (empty list)
        var mockItem = new Mock<BaseItem>();
        mockItem.Object.Path = filePath;
        mockItem.Setup(i => i.GetMediaStreams()).Returns([]);

        _service.SetItemLookup(filePath, mockItem.Object);

        var result = _service.CalculateStatistics();
        var stats = result.Libraries[0];

        // ClassifyAudioCodec returns "Unknown" for null codec -> extension fallback kicks in
        Assert.Equal(1, stats.MusicAudioCodecs["MP3"]);
        Assert.Equal(5_000_000, stats.MusicAudioCodecSizes["MP3"]);
    }

    [Fact]
    public void BuildItemLookup_PopulatesMapFromItems_AndSkipsItemsWithEmptyPath()
    {
        var pathA = TestPath("media", "movies", "A.mkv");
        var pathB = TestPath("media", "music", "B.flac");

        var itemA = new Mock<BaseItem>();
        itemA.SetupGet(i => i.Path).Returns(pathA);

        var itemB = new Mock<BaseItem>();
        itemB.SetupGet(i => i.Path).Returns(pathB);

        // A second item sharing pathA's path: TryAdd keeps the first, so the duplicate is dropped.
        var itemADuplicate = new Mock<BaseItem>();
        itemADuplicate.SetupGet(i => i.Path).Returns(pathA);

        // An item with no path must never enter the lookup (guards the FindByPath key space).
        var itemEmpty = new Mock<BaseItem>();
        itemEmpty.SetupGet(i => i.Path).Returns((string)null!);

        _libraryManagerMock.Setup(m => m.GetItemList(It.IsAny<InternalItemsQuery>()))
            .Returns([itemA.Object, itemB.Object, itemADuplicate.Object, itemEmpty.Object]);

        var baseService = new MediaStatisticsService(
            _libraryManagerMock.Object,
            _fileSystemMock.Object,
            TestMockFactory.CreatePluginLogService(),
            TestMockFactory.CreateLogger<MediaStatisticsService>().Object,
            TestMockFactory.CreateCleanupConfigHelper().Object);

        var snapshot = baseService.BuildItemLookup();
        var lookup = snapshot.Items;

        Assert.True(snapshot.IsComplete);
        Assert.Equal(2, lookup.Count);
        Assert.True(lookup.TryGetValue(pathA, out var firstItem));
        Assert.True(lookup.ContainsKey(pathB));
        // Case-insensitive keying: an upper-cased variant resolves to the same entry.
        Assert.True(lookup.ContainsKey(pathA.ToUpperInvariant()));
        // First writer wins on a duplicate path.
        Assert.Same(itemA.Object, firstItem);
    }

    /// <summary>
    /// Testable subclass for metadata extraction tests that provides control over both
    /// embedded subtitle detection and the item lookup dictionary.
    /// </summary>
    private sealed class TestableMetadataService(
        ILibraryManager libraryManager,
        IFileSystem fileSystem,
        Jellyfin.Plugin.JellyfinHelper.Services.PluginLog.IPluginLogService pluginLog,
        ILogger<MediaStatisticsService> logger,
        ICleanupConfigHelper configHelper)
        : MediaStatisticsService(libraryManager, fileSystem, pluginLog, logger, configHelper)
    {
        private readonly Dictionary<string, BaseItem> _itemLookup = new(StringComparer.OrdinalIgnoreCase);

        public void SetItemLookup(string filePath, BaseItem item)
            => _itemLookup[filePath] = item;

        internal override LibraryItemLookup BuildItemLookup()
            => new(new Dictionary<string, BaseItem>(_itemLookup, StringComparer.OrdinalIgnoreCase), true);

        internal override bool HasEmbeddedSubtitles(string filePath, IReadOnlyList<MediaStream>? streams)
            => false;
    }
}
