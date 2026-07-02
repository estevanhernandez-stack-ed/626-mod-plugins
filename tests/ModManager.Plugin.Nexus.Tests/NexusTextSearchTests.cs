using System.Net;
using ModManager.Plugins.Abstractions;

namespace ModManager.Plugin.Nexus.Tests;

// IModTextSearch over the plugin: POST /v2/graphql with the verified Search document (name WILDCARD +
// gameDomainName EQUALS), mapping data.mods.nodes onto SourceSearchHit. The happy-path fixture is the
// REAL response captured live from api.nexusmods.com on 2026-07-01 (Zipliner on
// deathstranding2onthebeach — trimmed to the fields the document selects). Read-path law throughout:
// offline / non-2xx / GraphQL errors body / malformed JSON / empty nodes all yield an empty list,
// never a throw — a failed search must not sink the loose-identify pass it feeds.
public class NexusTextSearchTests
{
    /// <summary>The live-captured response (2026-07-01), verbatim shape.</summary>
    private const string ZiplinerFixture =
        """{"data":{"mods":{"nodes":[{"modId":34,"name":"Zipliner 1.9.0 - Change zipline angle and cost after construction (QoL)","summary":"Now you can change zipline angles after construction (online as well). You can also change the zipline bandwidth cost now (500 > 0) (Steam & EGS)","author":"itschesko","endorsements":109,"game":{"domainName":"deathstranding2onthebeach"}}]}}}""";

    [Fact]
    public async Task SearchAsync_posts_the_graphql_document_and_maps_the_verified_response()
    {
        var h = new StubHandler(HttpStatusCode.OK, ZiplinerFixture);
        var src = h.Source();

        var hits = await src.SearchAsync("deathstranding2onthebeach", "Zipliner");

        // One POST to the GraphQL v2 endpoint, same header pattern as every other call.
        Assert.Equal("https://api.nexusmods.com/v2/graphql", h.Calls[0].Url);
        Assert.Equal("POST", h.Calls[0].Method);
        Assert.Equal("K", h.Calls[0].ApiKey);
        Assert.Equal("626-mod-launcher", h.Calls[0].AppName);
        Assert.Equal("application/json", h.Calls[0].Accept);
        Assert.Equal("application/json", h.Calls[0].ContentType);

        // The document + variables ride the body: WILDCARD name filter, EQUALS domain filter, and the
        // user text as a JSON variable value (never spliced into the document).
        Assert.Contains("op: WILDCARD", h.Calls[0].Body);
        Assert.Contains("op: EQUALS", h.Calls[0].Body);
        Assert.Contains("""
            "variables":{"name":"Zipliner","domain":"deathstranding2onthebeach"}
            """.Trim(), h.Calls[0].Body);

        var hit = Assert.Single(hits);
        Assert.Equal("deathstranding2onthebeach", hit.GameDomain);
        Assert.Equal(34, hit.ModId);
        Assert.Equal("Zipliner 1.9.0 - Change zipline angle and cost after construction (QoL)", hit.Name);
        Assert.Equal("itschesko", hit.Author);
        Assert.StartsWith("Now you can change zipline angles", hit.Summary);
        Assert.Equal(109, hit.EndorsementCount);
        // No page-url field in the v2 schema — the plugin derives it (same construction as MapMod).
        Assert.Equal("https://www.nexusmods.com/deathstranding2onthebeach/mods/34", hit.Url);
    }

    [Fact]
    public async Task SearchAsync_returns_empty_for_zero_nodes()
    {
        // The verified no-match shape (a nonsense query returns totalCount 0 + empty nodes, not an error).
        var h = new StubHandler(HttpStatusCode.OK, """{"data":{"mods":{"totalCount":0,"nodes":[]}}}""");
        var src = h.Source();

        Assert.Empty(await src.SearchAsync("deathstranding2onthebeach", "xyzzyqwerty999"));
    }

    [Fact]
    public async Task SearchAsync_returns_empty_on_non_2xx_never_throws()
    {
        var h = new StubHandler(HttpStatusCode.InternalServerError, "{}");
        var src = h.Source();

        Assert.Empty(await src.SearchAsync("skyrim", "sword"));
    }

    [Fact]
    public async Task SearchAsync_returns_empty_on_a_graphql_errors_body()
    {
        // GraphQL failures are a 200 with { "errors": [...] } and null/absent data.
        var h = new StubHandler(HttpStatusCode.OK,
            """{"errors":[{"message":"Field 'bogus' doesn't exist on type 'Query'"}],"data":null}""");
        var src = h.Source();

        Assert.Empty(await src.SearchAsync("skyrim", "sword"));
    }

    [Fact]
    public async Task SearchAsync_returns_empty_on_malformed_json()
    {
        var h = new StubHandler(HttpStatusCode.OK, "not json {{{");
        var src = h.Source();

        Assert.Empty(await src.SearchAsync("skyrim", "sword"));
    }

    [Fact]
    public async Task SearchAsync_returns_empty_when_the_transport_throws()
    {
        // Offline / DNS / TLS — the read-path law says degrade to empty, never throw.
        var h = new StubHandler(_ => throw new HttpRequestException("offline"));
        var src = h.Source();

        Assert.Empty(await src.SearchAsync("skyrim", "sword"));
    }

    [Fact]
    public async Task SearchAsync_skips_nodes_missing_modId_or_name_and_keeps_valid_ones()
    {
        // Per-node shape guards SKIP (continue), never abort: junk entries must not sink valid hits.
        var h = new StubHandler(HttpStatusCode.OK,
            """{"data":{"mods":{"nodes":[{"junk":1},{"name":"No id"},{"modId":7},{"modId":9,"name":"Valid","game":{"domainName":"skyrim"}}]}}}""");
        var src = h.Source();

        var hits = await src.SearchAsync("skyrim", "valid");

        var hit = Assert.Single(hits);
        Assert.Equal(9, hit.ModId);
        Assert.Equal("Valid", hit.Name);
    }

    [Fact]
    public async Task SearchAsync_falls_back_to_the_requested_domain_when_game_is_absent()
    {
        var h = new StubHandler(HttpStatusCode.OK,
            """{"data":{"mods":{"nodes":[{"modId":3,"name":"NoGameNode"}]}}}""");
        var src = h.Source();

        var hit = Assert.Single(await src.SearchAsync("windrose", "nogame"));
        Assert.Equal("windrose", hit.GameDomain);
        Assert.Equal("https://www.nexusmods.com/windrose/mods/3", hit.Url);
    }

    [Fact]
    public async Task SearchAsync_omits_apikey_when_no_key_but_keeps_tos_headers()
    {
        // The endpoint works unauthenticated (verified live) — the plugin still sends the ToS identity
        // headers on every request, key or not.
        var h = new StubHandler(HttpStatusCode.OK, ZiplinerFixture);
        var src = h.Source(apiKey: null);

        var hits = await src.SearchAsync("deathstranding2onthebeach", "Zipliner");

        Assert.Null(h.Calls[0].ApiKey);
        Assert.Equal("626-mod-launcher", h.Calls[0].AppName);
        Assert.Single(hits);
    }
}
