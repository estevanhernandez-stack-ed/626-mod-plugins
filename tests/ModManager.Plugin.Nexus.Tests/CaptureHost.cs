using System.Net;
using ModManager.Plugins.Abstractions;

namespace ModManager.Plugin.Nexus.Tests;

/// <summary>
/// Shared host stub that captures the outbound GraphQL body so tests can assert on the exact query
/// document/variables sent. Extracted from <c>NexusCatalogTests</c> (Task 2) so Task 4's
/// <c>BrowseCatalogAsyncTests</c> can reuse it instead of duplicating the pattern. Deliberately does NOT
/// implement <see cref="IAuthorizedSend"/> — <c>NexusModSource.SendAsync</c> takes the legacy per-call
/// fallback transport, which is still the SAME shared transport method <c>BrowseCatalogAsync</c> routes
/// through, so capturing the body here proves the routing without needing an authorized host.
/// </summary>
internal sealed class CaptureHost : IPluginHostServices
{
    public string? LastBody;
    public void AddModSource(IModSource s) { }
#pragma warning disable CS0618
    public string? GetCredential(string key) => null;
#pragma warning restore CS0618
    public HttpClient HttpClient { get; }
    public string AppVersion => "0.12.0";
    public CaptureHost() => HttpClient = new HttpClient(new Handler(this));
    private sealed class Handler(CaptureHost h) : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken c)
        {
            if (r.Content is not null) h.LastBody = await r.Content.ReadAsStringAsync(c);
            return new HttpResponseMessage(HttpStatusCode.OK)
                { Content = new StringContent("{\"data\":{\"mods\":{\"nodes\":[]}}}") };
        }
    }
}

/// <summary>
/// Host stub whose transport always throws <see cref="HttpRequestException"/> — models offline / DNS /
/// TLS failure. Used to prove the never-throws read-path law: a failing transport must degrade to
/// <see cref="ModManager.Plugins.Abstractions.CatalogPage.Empty"/>, never propagate the exception.
/// </summary>
internal sealed class FailingHost : IPluginHostServices
{
    public void AddModSource(IModSource s) { }
#pragma warning disable CS0618
    public string? GetCredential(string key) => null;
#pragma warning restore CS0618
    public HttpClient HttpClient { get; } = new(new Handler());
    public string AppVersion => "0.12.0";

    private sealed class Handler : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken c)
            => throw new HttpRequestException("simulated offline");
    }
}
