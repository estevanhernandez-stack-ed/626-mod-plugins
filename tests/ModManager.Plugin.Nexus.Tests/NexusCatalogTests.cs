using System.Net;
using ModManager.Plugins.Abstractions;

namespace ModManager.Plugin.Nexus.Tests;

// IModCatalog over the plugin: the SAME GraphQL v2 transport/parse path as IModTextSearch.SearchAsync,
// but the catalog query carries a server-side adult-exclusion filter so in-app discovery never surfaces
// adult/mature mods (no age-gating needed). The exact filter was LIVE-VERIFIED against
// api.nexusmods.com/v2/graphql on 2026-08-02: the ModsFilter input exposes `adultContent`
// (type BooleanFilterValue { value: Boolean!, op: FilterComparisonOperator }); running
// `adultContent: { value: false, op: EQUALS }` on skyrimspecialedition dropped totalCount 3974 -> 898
// and every returned node reported adultContent=false. See task-2-report.md for the introspection +
// before/after evidence.
public class NexusCatalogTests
{
    // Captures the outbound GraphQL body so we can assert the adult filter is present.
    private sealed class CaptureHost : IPluginHostServices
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

    [Fact]
    public async Task SearchCatalog_query_excludes_adult_content()
    {
        var host = new CaptureHost();
        var src = new NexusModSource(host);
        _ = await ((IModCatalog)src).SearchCatalogAsync("eldenring", "grace");
        Assert.NotNull(host.LastBody);
        // The exact adult-exclusion fragment verified live in Step 1 (field + false + EQUALS). Asserting
        // the whole fragment — not just the field name — proves the query EXCLUDES adult content rather
        // than merely mentioning the field; a guessed field the schema silently ignores would return
        // unfiltered (adult-included) results.
        Assert.Contains("adultContent: { value: false, op: EQUALS }", host.LastBody);
    }
}
