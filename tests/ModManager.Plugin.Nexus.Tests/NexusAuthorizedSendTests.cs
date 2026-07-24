using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using ModManager.Plugins.Abstractions;
using ModManager.Plugin.Nexus;
using Xunit;

namespace ModManager.Plugin.Nexus.Tests;

// Task 12 — host-authorized transport. NexusModSource.SendAsync now prefers IAuthorizedSend when the
// host implements it: the plugin builds an UNAUTHENTICATED HttpRequestMessage and hands it to
// host.SendAuthorizedAsync, which stamps the OAuth bearer server-side and sends. The plugin never
// reads/holds a token on that path — GetCredential is legacy-only, for hosts that predate OAuth and
// don't implement IAuthorizedSend.
public class NexusAuthorizedSendTests
{
    private sealed class FakeHost : IPluginHostServices, IAuthorizedSend
    {
        public HttpRequestMessage? LastRequest;
        public bool AuthorizedSendCalled;
        public void AddModSource(IModSource s) { }
#pragma warning disable CS0618 // GetCredential is obsolete under OAuth hosts — implementing it here is not a call site.
        public string? GetCredential(string key) => "SHOULD_NOT_BE_USED";
#pragma warning restore CS0618
        public HttpClient HttpClient { get; } = new(new StubHandler());
        public string AppVersion => "0.11.0";

        public Task<HttpResponseMessage> SendAuthorizedAsync(HttpRequestMessage request, string credentialKey, CancellationToken ct = default)
        {
            AuthorizedSendCalled = true;
            LastRequest = request;
            Assert.False(request.Headers.Contains("apikey")); // plugin must NOT stamp a key
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("{\"mod\":{}}"),
            });
        }

        private sealed class StubHandler : HttpMessageHandler
        {
            protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken c) =>
                Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{}") });
        }
    }

    [Fact]
    public async Task Uses_authorized_send_and_never_stamps_apikey()
    {
        var host = new FakeHost();
        var src = new NexusModSource(host);

        await src.FetchMetadataAsync(new SourceModRef(SourceId: "nexus", GameDomain: "eldenring", ModId: 42, Version: "1.0"));

        Assert.True(host.AuthorizedSendCalled);
    }

    // Legacy fallback: a host that does NOT implement IAuthorizedSend (pre-OAuth) still gets a working
    // plugin — SendAsync falls back to per-call GetCredential + an apikey header, exactly like today.
    private sealed class LegacyHost(HttpClient http, string? appVersion = "9.9.9") : IPluginHostServices
    {
        public void AddModSource(IModSource s) { }
#pragma warning disable CS0618
        public string? GetCredential(string key) => key == "nexus" ? "legacy-key" : null;
#pragma warning restore CS0618
        public HttpClient HttpClient { get; } = http;
        public string AppVersion => appVersion!;
    }

    [Fact]
    public async Task Falls_back_to_legacy_apikey_header_when_host_is_not_authorized_send()
    {
        var stub = new StubHandler(HttpStatusCode.OK, """{ "mod_id": 5, "name": "X" }""");
        var host = new LegacyHost(new HttpClient(stub));
        var src = new NexusModSource(host);

        await src.FetchMetadataAsync(new SourceModRef(SourceId: "nexus", GameDomain: "skyrim", ModId: 5, Version: "1.0"));

        Assert.Equal("legacy-key", stub.Calls[0].ApiKey);
    }
}
