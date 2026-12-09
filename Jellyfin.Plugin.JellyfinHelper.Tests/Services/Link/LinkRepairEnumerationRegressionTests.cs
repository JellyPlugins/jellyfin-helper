using System.IO.Abstractions;
using Jellyfin.Plugin.JellyfinHelper.Services.Link;
using Jellyfin.Plugin.JellyfinHelper.Tests.TestFixtures;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Link;

public sealed class LinkRepairEnumerationRegressionTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void APartialCandidateEnumerationNeverAuthorizesARepair(bool dryRun)
    {
        var paths = new FileSystem();
        // Only path operations are real; all filesystem access is mocked. Avoid TMPDIR and protected system roots.
        var directory = OperatingSystem.IsWindows() ? @"C:\jfh-test-media\link-candidates" : "/jfh-test-media/link-candidates";
        var original = paths.Path.Combine(directory, "Missing.mkv");
        var link = paths.Path.Combine(directory, "Movie.strm");
        var candidate = paths.Path.Combine(directory, "First.mkv");
        var directories = new Mock<IDirectory>();
        directories.Setup(x => x.Exists(directory)).Returns(true);
        directories.Setup(x => x.EnumerateFiles(directory)).Returns(PartialCandidates(candidate));
        var files = new Mock<IFile>();
        var filesystem = new Mock<IFileSystem>();
        filesystem.SetupGet(x => x.Path).Returns(paths.Path);
        filesystem.SetupGet(x => x.File).Returns(files.Object);
        filesystem.SetupGet(x => x.Directory).Returns(directories.Object);
        var handler = new Mock<ILinkHandler>();
        handler.Setup(x => x.ReadTarget(link)).Returns(original);
        var service = new LinkRepairService(filesystem.Object, [handler.Object], TestMockFactory.CreatePluginLogService(), TestMockFactory.CreateLogger<LinkRepairService>().Object);

        var result = service.ProcessLinkFile(link, handler.Object, dryRun);

        Assert.Equal(LinkFileStatus.Broken, result.Status);
        Assert.Null(result.NewTargetPath);
        directories.Verify(x => x.EnumerateFiles(directory), Times.Once);
        handler.Verify(x => x.WriteTarget(It.IsAny<string>(), It.IsAny<string>()), Times.Never);
    }

    private static IEnumerable<string> PartialCandidates(string first)
    {
        yield return first;
        throw new IOException("listing failed before a possible second candidate");
    }
}
