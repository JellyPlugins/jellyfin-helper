using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Common;

/// <summary>URI-native base paths retain reverse-proxy prefixes independently of the host filesystem.</summary>
public sealed class ProviderUriTests
{
    [Theory]
    [InlineData("https://provider.example", "https://provider.example/api/v1/movie/1")]
    [InlineData("https://provider.example/", "https://provider.example/api/v1/movie/1")]
    [InlineData("https://provider.example/seerr", "https://provider.example/seerr/api/v1/movie/1")]
    [InlineData("https://provider.example/seerr///", "https://provider.example/seerr/api/v1/movie/1")]
    [InlineData("https://provider.example/a%20b", "https://provider.example/a%20b/api/v1/movie/1")]
    [InlineData("http://provider.example:8080/arr", "http://provider.example:8080/arr/api/v1/movie/1")]
    [InlineData("https://provider.example/seerr?ignored=1#fragment", "https://provider.example/seerr/api/v1/movie/1")]
    public void ResolvingAnEndpointKeepsTheConfiguredBaseDirectory(string address, string expected)
    {
        var directory = ProviderUri.AsDirectory(new Uri(address));
        Assert.Equal(expected, new Uri(directory, "api/v1/movie/1").AbsoluteUri);
        Assert.Equal(directory, ProviderUri.AsDirectory(directory));
    }

    [Fact]
    public void MissingBaseUriIsRejected() => Assert.Throws<ArgumentNullException>(() => ProviderUri.AsDirectory(null!));
}
