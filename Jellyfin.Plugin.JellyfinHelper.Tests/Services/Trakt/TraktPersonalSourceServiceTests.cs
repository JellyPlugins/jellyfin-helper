using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.JellyfinHelper.Configuration;
using Jellyfin.Plugin.JellyfinHelper.Services.Trakt;
using Jellyfin.Plugin.JellyfinHelper.Services.Trakt.External;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Trakt;

/// <summary>
///     Verifies the personal-source service sourcing Trakt exclusively through the official Trakt plugin's token:
///     resolution, the cheap link check, availability, and the warmable-user enumeration. No network is touched
///     and no Plugin singleton is needed: the configuration is passed in as a parameter.
/// </summary>
public sealed class TraktPersonalSourceServiceTests
{
    private static readonly DateTimeOffset FarFuture = new(2099, 1, 1, 0, 0, 0, TimeSpan.Zero);

    private readonly Mock<IOfficialTraktPluginReader> _officialPlugin = new();

    private TraktPersonalSourceService CreateService()
        => new(_officialPlugin.Object, () => FarFuture);

    [Theory]
    [InlineData(true, true, true)]
    [InlineData(true, false, false)]
    [InlineData(false, false, null)]
    public void LinkStatusUsesOneAuthoritativeInventoryRead(bool complete, bool linked, bool? expected)
    {
        var user = Guid.NewGuid();
        _officialPlugin.Setup(value => value.IsPresent()).Returns(true);
        OfficialTraktToken? token = linked ? new OfficialTraktToken("synthetic", FarFuture) : null;
        _officialPlugin.Setup(value => value.TryReadToken(user, FarFuture, out token)).Returns(complete);
        Assert.Equal(expected, CreateService().GetLinkStatus(user, new PluginConfiguration { TraktSourcingEnabled = true }));
        _officialPlugin.Verify(value => value.TryReadToken(user, FarFuture, out token), Times.Once);
        _officialPlugin.Verify(value => value.TryGetToken(It.IsAny<Guid>(), It.IsAny<DateTimeOffset>()), Times.Never);
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public void LinkStatusDisabledOrAbsentDoesNotReadInventory(bool enabled, bool present)
    {
        _officialPlugin.Setup(value => value.IsPresent()).Returns(present);
        Assert.False(CreateService().GetLinkStatus(Guid.NewGuid(), new PluginConfiguration { TraktSourcingEnabled = enabled }));
        OfficialTraktToken? token = null;
        _officialPlugin.Verify(value => value.TryReadToken(It.IsAny<Guid>(), It.IsAny<DateTimeOffset>(), out token), Times.Never);
        Assert.Throws<ArgumentNullException>(() => CreateService().GetLinkStatus(Guid.NewGuid(), null!));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void OnlyACompleteInventoryCanConfirmAnUnlink(bool complete)
    {
        var user = Guid.NewGuid();
        _officialPlugin.Setup(value => value.IsPresent()).Returns(true);
        OfficialTraktToken? token = null;
        _officialPlugin.Setup(value => value.TryReadToken(user, It.IsAny<DateTimeOffset>(), out token)).Returns(complete);
        Assert.Equal(complete, CreateService().IsConfirmedUnlinked(user, new PluginConfiguration()));
    }

    [Theory]
    [InlineData("expected", true)]
    [InlineData("renewed", false)]
    [InlineData(null, false)]
    public void TransitionRevalidationRequiresTheSameCurrentCredential(string? current, bool matches)
    {
        var user = Guid.NewGuid();
        _officialPlugin.Setup(value => value.IsPresent()).Returns(true);
        _officialPlugin.Setup(value => value.TryGetToken(user, It.IsAny<DateTimeOffset>())).Returns(current is null ? null : new OfficialTraktToken(current, FarFuture));
        var expected = new TraktPersonalSource(OfficialTraktPluginReader.OfficialTraktClientId, "expected");
        Assert.Equal(matches, CreateService().IsCurrentSource(user, new PluginConfiguration(), expected));
    }

    [Fact]
    public void NewSourceChecksRejectNullConfiguration()
    {
        var service = CreateService();
        Assert.Throws<ArgumentNullException>(() => service.IsConfirmedUnlinked(Guid.NewGuid(), null!));
        Assert.Throws<ArgumentNullException>(() => service.IsCurrentSource(Guid.NewGuid(), null!, new TraktPersonalSource("client", "synthetic")));
    }

    [Fact]
    public void Ctor_NullDependency_Throws()
        => Assert.Throws<ArgumentNullException>(() => new TraktPersonalSourceService(null!));

    [Fact]
    public async Task ResolveAsync_NullConfig_Throws()
    {
        var sut = CreateService();

        await Assert.ThrowsAsync<ArgumentNullException>(() => sut.ResolveAsync(Guid.NewGuid(), null!, CancellationToken.None));
    }

    [Fact]
    public void IsLinked_NullConfig_Throws()
    {
        var sut = CreateService();

        Assert.Throws<ArgumentNullException>(() => sut.IsLinked(Guid.NewGuid(), null!));
    }

    [Fact]
    public void IsAvailable_NullConfig_Throws()
    {
        var sut = CreateService();

        Assert.Throws<ArgumentNullException>(() => sut.IsAvailable(null!));
    }

    [Fact]
    public async Task ResolveAsync_OfficialPresent_ReturnsOfficialSource()
    {
        var userId = Guid.NewGuid();
        _officialPlugin.Setup(p => p.IsPresent()).Returns(true);
        _officialPlugin.Setup(p => p.TryGetToken(userId, It.IsAny<DateTimeOffset>()))
            .Returns(new OfficialTraktToken("official-tok", FarFuture));
        var sut = CreateService();

        var source = await sut.ResolveAsync(userId, new PluginConfiguration(), CancellationToken.None);

        Assert.NotNull(source);
        Assert.Equal(OfficialTraktPluginReader.OfficialTraktClientId, source!.ClientId);
        Assert.Equal("official-tok", source.AccessToken);
    }

    [Fact]
    public async Task ResolveAsync_OfficialAbsent_ReturnsNull()
    {
        _officialPlugin.Setup(p => p.IsPresent()).Returns(false);
        var sut = CreateService();

        Assert.Null(await sut.ResolveAsync(Guid.NewGuid(), new PluginConfiguration(), CancellationToken.None));
    }

    [Fact]
    public async Task ResolveAsync_OfficialPresentButNoToken_ReturnsNull()
    {
        var userId = Guid.NewGuid();
        _officialPlugin.Setup(p => p.IsPresent()).Returns(true);
        _officialPlugin.Setup(p => p.TryGetToken(userId, It.IsAny<DateTimeOffset>()))
            .Returns((OfficialTraktToken?)null);
        var sut = CreateService();

        Assert.Null(await sut.ResolveAsync(userId, new PluginConfiguration(), CancellationToken.None));
    }

    [Fact]
    public void IsLinked_OfficialHasToken_ReturnsTrue()
    {
        var userId = Guid.NewGuid();
        _officialPlugin.Setup(p => p.IsPresent()).Returns(true);
        _officialPlugin.Setup(p => p.TryGetToken(userId, It.IsAny<DateTimeOffset>()))
            .Returns(new OfficialTraktToken("official-tok", FarFuture));
        var sut = CreateService();

        Assert.True(sut.IsLinked(userId, new PluginConfiguration()));
    }

    [Fact]
    public void IsLinked_OfficialAbsent_ReturnsFalse()
    {
        _officialPlugin.Setup(p => p.IsPresent()).Returns(false);
        var sut = CreateService();

        Assert.False(sut.IsLinked(Guid.NewGuid(), new PluginConfiguration()));
    }

    [Fact]
    public void IsAvailable_OfficialPresent_ReturnsTrue()
    {
        _officialPlugin.Setup(p => p.IsPresent()).Returns(true);
        var sut = CreateService();

        Assert.True(sut.IsAvailable(new PluginConfiguration()));
    }

    [Fact]
    public void IsAvailable_OfficialAbsent_ReturnsFalse()
    {
        _officialPlugin.Setup(p => p.IsPresent()).Returns(false);
        var sut = CreateService();

        Assert.False(sut.IsAvailable(new PluginConfiguration()));
    }

    [Fact]
    public void GetLinkedUserIds_OfficialPresent_ReturnsDedupedUsers()
    {
        var a = Guid.NewGuid();
        var b = Guid.NewGuid();
        _officialPlugin.Setup(p => p.IsPresent()).Returns(true);
        _officialPlugin.Setup(p => p.GetLinkedUserIds(It.IsAny<DateTimeOffset>())).Returns(new[] { a, b, a });
        var sut = CreateService();

        var ids = sut.GetLinkedUserIds();

        Assert.Equal(2, ids.Count);
        Assert.Contains(a, ids);
        Assert.Contains(b, ids);
    }

    [Fact]
    public void GetLinkedUserIds_OfficialAbsent_ReturnsEmpty()
    {
        _officialPlugin.Setup(p => p.IsPresent()).Returns(false);
        var sut = CreateService();

        Assert.Empty(sut.GetLinkedUserIds());
        _officialPlugin.Verify(p => p.GetLinkedUserIds(It.IsAny<DateTimeOffset>()), Times.Never);
    }
}
