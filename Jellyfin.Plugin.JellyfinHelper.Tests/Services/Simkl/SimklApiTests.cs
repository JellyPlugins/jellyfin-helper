using Jellyfin.Plugin.JellyfinHelper.Services.Simkl;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Simkl;

/// <summary>SIMKL base URL resolution.</summary>
public sealed class SimklApiTests
{
    private const string Fallback = "https://fallback.example.test";

    [Fact]
    public void BaseUrls_DefaultToTheSimklHosts()
    {
        Assert.Equal("https://api.simkl.com", SimklApi.BaseUrl);
        Assert.Equal("https://data.simkl.in", SimklApi.CdnBaseUrl);
    }

    [Theory]
    [InlineData("http://127.0.0.1:8099/", "http://127.0.0.1:8099")]
    [InlineData("https://mock.example.test/simkl", "https://mock.example.test/simkl")]
    [InlineData(null, Fallback)]
    [InlineData("  ", Fallback)]
    [InlineData("not a url", Fallback)]
    [InlineData("ftp://mock.example.test", Fallback)]
    public void ResolveBaseUrl_AcceptsOnlyAbsoluteHttpOverrides(string? fromEnv, string expected)
        => Assert.Equal(expected, SimklApi.ResolveBaseUrl(fromEnv, Fallback));
}
