using System.Text.Json;
using ModManager.Plugins.Abstractions;

namespace ModManager.Plugin.Nexus.Tests;

// Query-shape tests for the Phase 2 single-mod detail document. Every token asserted here was
// LIVE-VERIFIED against api.nexusmods.com/v2/graphql on 2026-08-03 (see the plan's "Live-verified
// GraphQL facts") — most notably that BOTH mod(modId:, gameId:) arguments are ID!, NOT Int!. Declaring
// Int! is rejected live with "Type mismatch on variable $m and argument modId (Int! / ID!)", and per the
// swallow-errors read-path law that failure would surface only as a silently empty detail — invisible to
// a token-matching test that accepted Int!, so the bang + the ID type are both pinned here.
public class CatalogQueryBuilderDetailTests
{
    private static CatalogQueryBuilder.Built Built(int gameId, int modId) => CatalogQueryBuilder.BuildDetail(gameId, modId);

    [Fact]
    public void Declares_both_arguments_as_ID_not_Int()
    {
        var built = Built(2725, 577);
        Assert.Contains("$modId: ID!", built.Document);
        Assert.Contains("$gameId: ID!", built.Document);
        Assert.DoesNotContain("Int!", built.Document);
    }

    [Fact]
    public void Passes_modId_and_gameId_as_variables()
    {
        var built = Built(2725, 577);
        Assert.Equal(577, built.Variables["modId"]);
        Assert.Equal(2725, built.Variables["gameId"]);
    }

    [Fact]
    public void Requests_uid_and_the_flat_requirement_fields()
    {
        var doc = Built(2725, 577).Document;
        Assert.Contains("uid", doc);
        Assert.Contains("modRequirements", doc);
        Assert.Contains("nexusRequirements", doc);
        // ModRequirement is FLAT — no nested modRequired object.
        Assert.DoesNotContain("modRequired {", doc);
        foreach (var f in new[] { "modId", "modName", "notes", "url", "externalRequirement" })
            Assert.Contains(f, doc);
        // dlcRequirements is a single ModRequirementsDlc, not a paged nodes list.
        Assert.Contains("dlcRequirements", doc);
        Assert.DoesNotContain("dlcRequirements { nodes", doc);
    }

    [Fact]
    public void Requests_viewer_state_and_card_fields()
    {
        var doc = Built(2725, 577).Document;
        foreach (var f in new[]
        {
            "modId", "name", "version", "author", "summary", "description", "adultContent",
            "endorsements", "downloads", "updatedAt", "pictureUrl", "modCategory", "uploader",
            "viewerEndorsed", "viewerTracked", "viewerDownloaded",
        })
            Assert.Contains(f, doc);
    }
}

// Browse node-selection tests — the storefront card selection must now also request uid + gameId so a
// card can open detail and act on the mod. This is the ONLY change to the browse document in Task 3.
public class CatalogQueryBuilderBrowseNowRequestsUidTests
{
    [Fact]
    public void Browse_document_now_requests_uid_and_gameId()
    {
        var doc = CatalogQueryBuilder.Build(new CatalogQuery("palworld")).Document;
        Assert.Contains("uid", doc);
        Assert.Contains("gameId", doc);
    }
}

// Response-mapping tests for the detail document -> CatalogDetail. JSON shapes below are the
// live-verified 2026-08-03 response fields. Read-path law: a missing/renamed/null field at ANY level
// must degrade to a null property, never throw; {"data":{"mod":null}} must yield null cleanly.
public class MapDetailTests
{
    private const string Json = """
    { "data": { "mod": {
        "modId": 577, "uid": "26040386720381", "name": "MapUnlocker", "version": "1.2",
        "author": "W1ns", "summary": "Unlocks the map.",
        "description": "[b]Features:[/b]\n<br />[list]\n<br />[*][b]In Game UI[/b]\n<br />[/list]",
        "adultContent": false, "endorsements": 8930, "downloads": 500000,
        "updatedAt": "2026-01-22T10:04:07Z",
        "pictureUrl": "https://staticdelivery.nexusmods.com/mods/6063/images/x.png",
        "thumbnailLargeUrl": "https://staticdelivery.nexusmods.com/mods/6063/images/thumb.png",
        "modCategory": { "name": "Gameplay" },
        "uploader": { "name": "W1ns", "memberId": 12345 },
        "game": { "domainName": "palworld" },
        "viewerEndorsed": false, "viewerTracked": true, "viewerDownloaded": true,
        "modRequirements": {
          "nexusRequirements": { "totalCount": 2, "nodes": [
            { "modId": 12, "modName": "UE4SS", "notes": "Needed to load the mod", "url": null, "externalRequirement": false },
            { "modId": "0", "modName": "Community Patch", "notes": "Fix pack", "url": "https://github.com/x/y", "externalRequirement": true }
          ] },
          "dlcRequirements": { "gameExpansion": "Base", "notes": "None" }
        }
    } } }
    """;

    private static CatalogDetail? Map(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return NexusModSource.MapDetailForTests(doc.RootElement);
    }

    [Fact]
    public void Maps_the_scalar_fields()
    {
        var d = Map(Json)!;
        Assert.Equal(577, d.ModId);
        Assert.Equal("26040386720381", d.Uid);
        Assert.Equal("MapUnlocker", d.Name);
        Assert.Equal("W1ns", d.Author);
        Assert.Equal("W1ns", d.Uploader);
        Assert.Equal("1.2", d.Version);
        Assert.Equal("Unlocks the map.", d.Summary);
        Assert.Equal(8930, d.EndorsementCount);
        Assert.Equal(500000, d.DownloadCount);
        Assert.Equal(2026, d.UpdatedAt!.Value.Year);
        Assert.Equal("Gameplay", d.Category);
        Assert.Equal("https://www.nexusmods.com/palworld/mods/577", d.Url);
    }

    [Fact]
    public void DescriptionRaw_is_kept_raw_untouched()
    {
        var d = Map(Json)!;
        // The plugin never converts BBCode/HTML — that's a Core concern (ModDescriptionText).
        Assert.Contains("[b]Features:[/b]", d.DescriptionRaw);
        Assert.Contains("<br />", d.DescriptionRaw);
    }

    [Fact]
    public void ImageUrl_prefers_pictureUrl()
    {
        Assert.StartsWith("https://staticdelivery.nexusmods.com/mods/6063/images/x.png", Map(Json)!.ImageUrl);
    }

    [Fact]
    public void Maps_viewer_state()
    {
        var d = Map(Json)!;
        Assert.False(d.ViewerEndorsed);
        Assert.True(d.ViewerTracked);
        Assert.True(d.ViewerDownloaded);
    }

    [Fact]
    public void Maps_internal_requirement()
    {
        var req = Map(Json)!.Requirements[0];
        Assert.Equal("UE4SS", req.Name);
        Assert.Equal(12, req.ModId);
        Assert.Equal("Needed to load the mod", req.Notes);
        Assert.False(req.External);
    }

    [Fact]
    public void External_requirement_maps_modId_string_zero_to_null_ModId()
    {
        var req = Map(Json)!.Requirements[1];
        Assert.Equal("Community Patch", req.Name);
        Assert.Null(req.ModId); // modId arrives as the STRING "0" in this position
        Assert.True(req.External);
        Assert.Equal("https://github.com/x/y", req.Url);
    }

    [Fact]
    public void Null_mod_yields_null_without_throwing()
    {
        Assert.Null(Map("""{ "data": { "mod": null } }"""));
    }

    [Fact]
    public void Malformed_shape_yields_null_without_throwing()
    {
        // Malformed JSON TEXT is handled one layer up, in GetModDetailAsync's try/catch (see
        // GetModDetailAsyncTests.Never_throws_on_malformed_json) — MapDetail itself only ever receives an
        // already-parsed JsonElement, so this covers shape failures within a valid JSON document.
        Assert.Null(Map("""{ "errors": [ { "message": "nope" } ] }"""));
        Assert.Null(Map("""{ "data": { } }"""));
    }

    [Fact]
    public void Missing_requirements_yields_an_empty_list_not_null()
    {
        const string sparse = """
        { "data": { "mod": { "modId": 5, "uid": "999", "name": "Bare" } } }
        """;
        var d = Map(sparse)!;
        Assert.NotNull(d.Requirements);
        Assert.Empty(d.Requirements);
    }
}

// End-to-end IModCatalogDetail tests — join CatalogQueryBuilder.BuildDetail + the shared SendAsync
// transport + MapDetail. Never throws on a failing transport (offline / bad JSON / GraphQL errors).
public class GetModDetailAsyncTests
{
    [Fact]
    public async Task Posts_the_built_detail_document_with_ID_variables()
    {
        var host = new CaptureHost(); // canned response; the important thing is the OUTBOUND body
        var src = new NexusModSource(host);
        _ = await ((IModCatalogDetail)src).GetModDetailAsync(gameId: 2725, modId: 577);

        Assert.NotNull(host.LastBody);
        Assert.Contains("$modId: ID!", host.LastBody);
        Assert.Contains("$gameId: ID!", host.LastBody);
    }

    [Fact]
    public async Task Never_throws_on_a_failed_transport()
    {
        var src = new NexusModSource(new FailingHost());
        var detail = await ((IModCatalogDetail)src).GetModDetailAsync(gameId: 2725, modId: 577);
        Assert.Null(detail);
    }

    [Fact]
    public async Task Never_throws_on_a_graphql_errors_body()
    {
        var handler = new StubHandler(System.Net.HttpStatusCode.OK, """{ "errors": [ { "message": "nope" } ] }""");
        var src = handler.Source();
        var detail = await ((IModCatalogDetail)src).GetModDetailAsync(gameId: 2725, modId: 577);
        Assert.Null(detail);
    }

    [Fact]
    public async Task Never_throws_on_a_non_2xx_response()
    {
        var handler = new StubHandler(System.Net.HttpStatusCode.InternalServerError, "{}");
        var src = handler.Source();
        var detail = await ((IModCatalogDetail)src).GetModDetailAsync(gameId: 2725, modId: 577);
        Assert.Null(detail);
    }

    [Fact]
    public async Task Never_throws_on_malformed_json()
    {
        var handler = new StubHandler(System.Net.HttpStatusCode.OK, "not json");
        var src = handler.Source();
        var detail = await ((IModCatalogDetail)src).GetModDetailAsync(gameId: 2725, modId: 577);
        Assert.Null(detail);
    }
}
