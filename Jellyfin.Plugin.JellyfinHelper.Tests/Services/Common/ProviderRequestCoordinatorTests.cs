using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using Jellyfin.Plugin.JellyfinHelper.Services.Common;
using Xunit;

namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Common;

/// <summary>Shared upstream cooldown, bounded response lifetimes and cancellation without real provider traffic.</summary>
public sealed class ProviderRequestCoordinatorTests
{
    private static ResourceBudget Healthy() => new(() => new ResourceUsage(0, 100, 0, 2_147_483_648, 8));

    [Fact]
    public void DeferredExceptionSupportsStandardConstructorsAndRetainsOriginalCause()
    {
        var cause = new IOException("original failure");
        Assert.False(string.IsNullOrWhiteSpace(new ProviderDeferredException().Message));
        Assert.Equal("deferral", new ProviderDeferredException("deferral").Message);
        var failure = new ProviderDeferredException("deferral", cause);
        Assert.Equal("deferral", failure.Message);
        Assert.Same(cause, failure.InnerException);
        var timed = new ProviderDeferredException(TimeSpan.FromSeconds(90), HttpStatusCode.TooManyRequests, "cooldown");
        Assert.Equal(TimeSpan.FromSeconds(90), timed.RetryAfter);
        Assert.Equal(HttpStatusCode.TooManyRequests, timed.StatusCode);
    }

    [Fact]
    public async Task ThrowingBodyDisposalStillReleasesTheOwnedResponseBudget()
    {
        using var coordinator = new ProviderRequestCoordinator(Healthy());
        using var client = new HttpClient(new ProviderResilienceHandler(coordinator, "seerr")
        {
            InnerHandler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new ThrowingDisposeContent() }))
        });
        using var request = Request();
        var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        Assert.Equal(1, coordinator.CaptureStatistics().ActiveRequests);
        Assert.Throws<IOException>(() => response.Dispose());
        Assert.Equal(0, coordinator.CaptureStatistics().ActiveRequests);
        Assert.Equal(0, coordinator.CaptureStatistics().QueuedRequests);
    }

    private static HttpRequestMessage Request(string bearer = "first-user", string apiKey = "private-app-key", string host = "provider.example.test")
    {
        var request = new HttpRequestMessage(HttpMethod.Get, new Uri($"https://{host}/api/v1/movie/77"));
        request.Headers.Add("X-Api-Key", apiKey);
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", bearer);
        return request;
    }

    private sealed class ThrowingDisposeContent : HttpContent
    {
        protected override Task SerializeToStreamAsync(Stream stream, System.Net.TransportContext? context) => Task.CompletedTask;

        protected override bool TryComputeLength(out long length)
        {
            length = 0;
            return true;
        }

        protected override void Dispose(bool disposing)
        {
            base.Dispose(disposing);
            if (disposing) throw new IOException("body disposal unavailable");
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RetryAfterAppliesAcrossUsersSharingTheSameProviderAppAndExpiresAtTheRequestedDeadline(bool httpDate)
    {
        var now = new DateTime(2030, 1, 1, 0, 0, 0, DateTimeKind.Utc);
        using var coordinator = new ProviderRequestCoordinator(Healthy(), () => now, 4, 8, 4);
        var calls = 0;
        using var client = new HttpClient(new ProviderResilienceHandler(coordinator, "seerr")
        {
            InnerHandler = new Handler((_, _) =>
            {
                calls++;
                var response = new HttpResponseMessage(calls == 1 ? HttpStatusCode.TooManyRequests : HttpStatusCode.OK) { Content = new StringContent("[]") };
                if (calls == 1) response.Headers.RetryAfter = httpDate ? new RetryConditionHeaderValue(new DateTimeOffset(now.AddSeconds(90))) : new RetryConditionHeaderValue(TimeSpan.FromSeconds(90));
                return Task.FromResult(response);
            })
        });
        using (var request = Request())
        using (var response = await client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken)) Assert.Equal(HttpStatusCode.TooManyRequests, response.StatusCode);
        now = now.AddSeconds(30);
        using (var request = Request("second-user"))
        {
            var deferred = await Assert.ThrowsAsync<ProviderDeferredException>(() => client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken));
            Assert.Equal(TimeSpan.FromSeconds(60), deferred.RetryAfter);
        }

        Assert.Equal(1, calls);
        var diagnostics = JsonSerializer.Serialize(coordinator.CaptureStatistics());
        Assert.DoesNotContain("private-app-key", diagnostics, StringComparison.Ordinal);
        Assert.DoesNotContain("first-user", diagnostics, StringComparison.Ordinal);
        Assert.DoesNotContain("provider.example.test", diagnostics, StringComparison.Ordinal);
        now = now.AddSeconds(61);
        using (var request = Request("second-user"))
        using (var response = await client.SendAsync(request, TestContext.Current.CancellationToken)) Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, calls);
    }

    [Fact]
    public async Task OneUsersAuthFailureDoesNotPauseAnotherUserOrAnotherProviderConfiguration()
    {
        using var coordinator = new ProviderRequestCoordinator(Healthy());
        var calls = 0;
        using var client = new HttpClient(new ProviderResilienceHandler(coordinator, "trakt")
        {
            InnerHandler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(++calls == 1 ? HttpStatusCode.Unauthorized : HttpStatusCode.OK) { Content = new StringContent("[]") }))
        });
        using (var request = Request())
        using (var response = await client.SendAsync(request, TestContext.Current.CancellationToken)) Assert.Equal(HttpStatusCode.Unauthorized, response.StatusCode);
        using (var request = Request("another-user"))
        using (var response = await client.SendAsync(request, TestContext.Current.CancellationToken)) Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.Equal(2, calls);
        Assert.Equal(default, Assert.Single(coordinator.CaptureStatistics().Scopes).RetryAtUtc);
    }

    [Fact]
    public async Task ResponseBudgetIsHeldThroughBodyOwnershipAndCancelledQueuedWaitersReleaseTheirAdmission()
    {
        using var coordinator = new ProviderRequestCoordinator(Healthy(), () => DateTime.UtcNow, 1, 1, 2);
        var calls = 0;
        using var client = new HttpClient(new ProviderResilienceHandler(coordinator, "arr")
        {
            InnerHandler = new Handler((_, _) => { calls++; return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") }); })
        });
        using var firstRequest = Request();
        using var first = await client.SendAsync(firstRequest, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        using var cancelled = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        using var secondRequest = Request();
        var waiting = client.SendAsync(secondRequest, HttpCompletionOption.ResponseHeadersRead, cancelled.Token);
        Assert.False(waiting.IsCompleted);
        Assert.Equal(1, coordinator.CaptureStatistics().ActiveRequests);
        Assert.Equal(1, coordinator.CaptureStatistics().QueuedRequests);
        using (var thirdRequest = Request()) await Assert.ThrowsAsync<ProviderDeferredException>(() => client.SendAsync(thirdRequest, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken));
        cancelled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => waiting);
        Assert.Equal(0, coordinator.CaptureStatistics().QueuedRequests);
        Assert.Equal(1, calls);
        first.Dispose();
        using (var nextRequest = Request())
        using (var next = await client.SendAsync(nextRequest, TestContext.Current.CancellationToken)) Assert.Equal(HttpStatusCode.OK, next.StatusCode);
        Assert.Equal(2, calls);
        Assert.Equal(0, coordinator.CaptureStatistics().ActiveRequests);
    }

    [Fact]
    public async Task ActiveScopesCannotBeEvictedToGrowTheRegistryButAnInactiveScopeCanReleaseCapacity()
    {
        using var coordinator = new ProviderRequestCoordinator(Healthy(), () => DateTime.UtcNow, 2, 2, 1);
        using var client = new HttpClient(new ProviderResilienceHandler(coordinator, "arr")
        {
            InnerHandler = new Handler((_, _) => Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("[]") }))
        });
        using var firstRequest = Request();
        using var first = await client.SendAsync(firstRequest, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken);
        using (var secondRequest = Request(host: "another-provider.example.test")) await Assert.ThrowsAsync<ProviderDeferredException>(() => client.SendAsync(secondRequest, HttpCompletionOption.ResponseHeadersRead, TestContext.Current.CancellationToken));
        first.Dispose();
        using (var nextRequest = Request(host: "another-provider.example.test"))
        using (var next = await client.SendAsync(nextRequest, TestContext.Current.CancellationToken)) Assert.Equal(HttpStatusCode.OK, next.StatusCode);
        Assert.Equal(1, coordinator.CaptureStatistics().ScopeEntries);
    }

    [Fact]
    public async Task RuntimePressureDefersNewProviderWorkBeforeNetworkOrQueueAdmission()
    {
        var resources = new ResourceBudget(() => new ResourceUsage(99, 100, 0, 1000, 8));
        using var coordinator = new ProviderRequestCoordinator(resources);
        using var request = Request();
        await Assert.ThrowsAsync<ProviderDeferredException>(() => coordinator.EnterAsync(request, "seerr", TestContext.Current.CancellationToken));
        Assert.Equal(1, resources.Deferrals);
        Assert.Equal(0, coordinator.CaptureStatistics().ScopeEntries);
        Assert.Equal(0, coordinator.CaptureStatistics().ActiveRequests);
    }

    private sealed class Handler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) => send(request, cancellationToken);
    }
}
