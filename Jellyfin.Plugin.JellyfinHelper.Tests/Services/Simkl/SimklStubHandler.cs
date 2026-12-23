namespace Jellyfin.Plugin.JellyfinHelper.Tests.Services.Simkl;

/// <summary>Answers SIMKL requests from a delegate, with no network.</summary>
internal sealed class SimklStubHandler(Func<HttpRequestMessage, CancellationToken, Task<HttpResponseMessage>> send) : HttpMessageHandler
{
    protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        => send(request, cancellationToken);
}
