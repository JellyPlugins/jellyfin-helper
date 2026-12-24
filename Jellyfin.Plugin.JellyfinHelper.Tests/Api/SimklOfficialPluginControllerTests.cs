using Jellyfin.Plugin.JellyfinHelper.Api;
using Jellyfin.Plugin.JellyfinHelper.Services.Simkl.External;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Moq;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Api;

/// <summary>
///     Verifies the official-SIMKL-plugin status endpoint reports the reader's presence probe, to admins only.
/// </summary>
public class SimklOfficialPluginControllerTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void GetOfficialPluginStatus_ReflectsReaderPresence(bool present)
    {
        var officialPlugin = new Mock<IOfficialSimklPluginReader>();
        officialPlugin.Setup(p => p.IsPresent()).Returns(present);

        var result = new SimklOfficialPluginController(officialPlugin.Object).GetOfficialPluginStatus();

        var ok = Assert.IsType<OkObjectResult>(result.Result);
        var body = Assert.IsType<OfficialSimklPluginStatusResponse>(ok.Value);
        Assert.Equal(present, body.Present);
    }

    [Fact]
    public void Endpoint_RequiresElevationUnderTheSimklRoute()
    {
        var type = typeof(SimklOfficialPluginController);

        var authorize = Assert.Single(type.GetCustomAttributes(typeof(AuthorizeAttribute), false).Cast<AuthorizeAttribute>());
        Assert.Equal("RequiresElevation", authorize.Policy);
        var route = Assert.Single(type.GetCustomAttributes(typeof(RouteAttribute), false).Cast<RouteAttribute>());
        Assert.Equal("JellyfinHelper/Simkl", route.Template);
    }
}
