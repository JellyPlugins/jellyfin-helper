using System.Net;
using System.Net.Http.Headers;
using System.Text;
using Jellyfin.Plugin.JellyfinHelper.Services.Simkl;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Simkl;

/// <summary>A SIMKL 429 means a different wait depending on its body.</summary>
public sealed class SimklRateLimitHandlerTests
{
    [Theory]
    [InlineData("{\"error\":\"rate_limit\"}", 45000, 1)]
    [InlineData("{\"error\":\"user_limit_exceeded\"}", 45000, 45000)]
    [InlineData("{\"error\":\"app_limit_exceeded\"}", 45000, 45000)]
    [InlineData("<html>slow down</html>", 60, 60)]
    [InlineData("[1]", 60, 60)]
    [InlineData("{\"error\":\"\\ud800\"}", 60, 60)]
    public async Task RetryAfter_FollowsTheBody(string body, int supplied, int expected)
    {
        using var response = await SendAsync(HttpStatusCode.TooManyRequests, new StringContent(body), supplied);

        Assert.Equal(TimeSpan.FromSeconds(expected), response.Headers.RetryAfter?.Delta);
        Assert.Equal(body, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OversizedBody_KeepsTheHeaderAndStaysReadable(bool knownLength)
    {
        var body = "{\"error\":\"rate_limit\",\"message\":\"" + new string('x', 5000) + "\"}";
        var bytes = Encoding.UTF8.GetBytes(body);
        HttpContent content = knownLength ? new ByteArrayContent(bytes) : new StreamContent(new UnseekableStream(bytes));

        using var response = await SendAsync(HttpStatusCode.TooManyRequests, content, 60);

        Assert.Equal(TimeSpan.FromSeconds(60), response.Headers.RetryAfter?.Delta);
        Assert.Equal(body, await response.Content.ReadAsStringAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task OtherStatuses_AreLeftAlone()
    {
        using var response = await SendAsync(HttpStatusCode.ServiceUnavailable, new StringContent("{\"error\":\"rate_limit\"}"), 60);

        Assert.Equal(TimeSpan.FromSeconds(60), response.Headers.RetryAfter?.Delta);
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpStatusCode status, HttpContent content, int retryAfter)
    {
        var upstream = new HttpResponseMessage(status) { Content = content };
        upstream.Headers.RetryAfter = new RetryConditionHeaderValue(TimeSpan.FromSeconds(retryAfter));
        using var invoker = new HttpMessageInvoker(new SimklRateLimitHandler { InnerHandler = new SimklStubHandler((_, _) => Task.FromResult(upstream)) });
        using var request = new HttpRequestMessage(HttpMethod.Get, "https://api.example.test/sync/activities");
        return await invoker.SendAsync(request, TestContext.Current.CancellationToken);
    }

    private sealed class UnseekableStream(byte[] bytes) : MemoryStream(bytes)
    {
        public override bool CanSeek => false;
    }
}
