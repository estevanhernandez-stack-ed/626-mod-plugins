using System.Text.Json;
using ModManager.Plugins.Abstractions;

namespace ModManager.Plugin.Nexus.Tests;

// Query-shape tests for the Phase 1 browse document. Every token asserted here was LIVE-VERIFIED against
// api.nexusmods.com/v2/graphql on 2026-08-02 — a guessed field/sort is silently ignored by the server and
// would return unfiltered or unsorted results, so the exact fragments are pinned.
public class CatalogQueryBuilderTests
{
    private static string Doc(CatalogQuery q) => CatalogQueryBuilder.Build(q).Document;

    [Fact]
    public void Default_listing_is_endorsement_sorted_and_adult_excluded()
    {
        var doc = Doc(new CatalogQuery("palworld"));
        Assert.Contains("sort: [{ endorsements: { direction: DESC } }]", doc);
        Assert.Contains("adultContent: { value: false, op: EQUALS }", doc);
        Assert.DoesNotContain("name: { value:", doc);       // no text filter on the default view
        Assert.DoesNotContain("categoryName: { value:", doc); // no category filter by default
    }

    [Theory]
    [InlineData(CatalogSort.MostDownloaded, "sort: [{ downloads: { direction: DESC } }]")]
    [InlineData(CatalogSort.RecentlyUpdated, "sort: [{ updatedAt: { direction: DESC } }]")]
    [InlineData(CatalogSort.RecentlyAdded, "sort: [{ createdAt: { direction: DESC } }]")]
    public void Each_sort_view_emits_its_verified_token(CatalogSort sort, string expected)
    {
        Assert.Contains(expected, Doc(new CatalogQuery("palworld", Sort: sort)));
    }

    [Fact]
    public void Text_search_with_default_sort_uses_relevance_no_sort_argument()
    {
        // An exact match must not be buried under popularity.
        var doc = Doc(new CatalogQuery("palworld", Text: "minimap"));
        Assert.Contains("name: { value: $name, op: WILDCARD }", doc);
        Assert.DoesNotContain("sort:", doc);
    }

    [Fact]
    public void Text_search_with_explicit_sort_keeps_that_sort()
    {
        var doc = Doc(new CatalogQuery("palworld", Text: "minimap", Sort: CatalogSort.MostDownloaded));
        Assert.Contains("name: { value: $name, op: WILDCARD }", doc);
        Assert.Contains("sort: [{ downloads: { direction: DESC } }]", doc);
    }

    [Fact]
    public void Category_filter_uses_the_verified_categoryName_shape_and_a_variable()
    {
        var built = CatalogQueryBuilder.Build(new CatalogQuery("palworld", Category: "Gameplay"));
        Assert.Contains("categoryName: { value: $category, op: EQUALS }", built.Document);
        Assert.Equal("Gameplay", built.Variables["category"]);
        // User-supplied text never lands in the document itself.
        Assert.DoesNotContain("Gameplay", built.Document);
    }

    [Fact]
    public void Requests_facets_viewer_state_and_card_fields()
    {
        var doc = Doc(new CatalogQuery("palworld"));
        Assert.Contains("facets: { categoryName: [] }", doc); // the ONLY correct mod-category source
        Assert.Contains("totalCount", doc);
        Assert.Contains("facetsData", doc);
        foreach (var f in new[]
        {
            "thumbnailUrl", "downloads", "version", "updatedAt", "modCategory",
            "viewerDownloaded", "viewerEndorsed", "viewerUpdateAvailable", "viewerTracked",
        })
            Assert.Contains(f, doc);
    }

    [Fact]
    public void Paging_rides_as_variables()
    {
        var built = CatalogQueryBuilder.Build(new CatalogQuery("palworld", Offset: 40, Count: 20));
        Assert.Equal(40, built.Variables["offset"]);
        Assert.Equal(20, built.Variables["count"]);
        Assert.Contains("offset: $offset", built.Document);
        Assert.Contains("count: $count", built.Document);
    }

    [Fact]
    public void Only_used_variables_are_declared()
    {
        // GraphQL rejects a declared-but-unused variable, so the declaration list must be dynamic.
        var noText = Doc(new CatalogQuery("palworld"));
        Assert.DoesNotContain("$name:", noText);
        Assert.DoesNotContain("$category:", noText);

        var withBoth = Doc(new CatalogQuery("palworld", Text: "x", Category: "Gameplay"));
        // NON-NULL declarations. The filter arguments are String!, and Nexus rejects a nullable variable
        // ("Nullability mismatch on variable $name"). That failure is invisible to a token-matching test
        // and — per the swallow-errors read-path law — surfaces only as a silently EMPTY result set, so
        // the bang is pinned here. Live-caught 2026-08-02 by executing the built document pre-release.
        Assert.Contains("$name: String!", withBoth);
        Assert.Contains("$category: String!", withBoth);
    }

    [Fact]
    public void Blank_text_is_treated_as_no_text()
    {
        var doc = Doc(new CatalogQuery("palworld", Text: "   "));
        Assert.DoesNotContain("name: { value:", doc);
        Assert.Contains("sort: [{ endorsements: { direction: DESC } }]", doc); // falls back to the listing
    }
}

// Response-mapping tests for the Phase 1 browse document -> CatalogPage. The JSON shapes below are the
// live-verified 2026-08-02 response fields (see the plan's "Live-verified GraphQL facts"). Read-path law:
// a missing/renamed/null field at ANY level must degrade to a null property or empty page, never throw.
public class CatalogPageMappingTests
{
    // A representative response in the exact live shape (field names verified 2026-08-02).
    private const string Json = """
    { "data": { "mods": {
        "totalCount": 2727,
        "facetsData": { "categoryName": { "Gameplay": 1238, "Pals": 359, "Visuals": 239 } },
        "nodes": [
          { "modId": 577, "uid": "26040386716225", "gameId": 6063, "name": "MapUnlocker", "summary": "Unlocks the map.", "author": "W1ns",
            "endorsements": 8930, "downloads": 500000, "version": "1.2", "fileSize": 1024,
            "updatedAt": "2026-01-22T10:04:07Z",
            "thumbnailUrl": "https://staticdelivery.nexusmods.com/mods/6063/images/thumbnails/x.png",
            "modCategory": { "name": "Gameplay" }, "game": { "domainName": "palworld" },
            "viewerDownloaded": true, "viewerEndorsed": false,
            "viewerUpdateAvailable": true, "viewerTracked": false }
        ] } } }
    """;

    private static CatalogPage Map(string json)
    {
        using var doc = JsonDocument.Parse(json);
        return NexusModSource.MapBrowsePageForTests(doc.RootElement, "palworld");
    }

    [Fact]
    public void Maps_total_count_and_categories_from_facets()
    {
        var page = Map(Json);
        Assert.Equal(2727, page.TotalCount);
        Assert.Equal(3, page.Categories.Count);
        // Ordered by count descending so the filter dropdown leads with the biggest buckets.
        Assert.Equal("Gameplay", page.Categories[0].Name);
        Assert.Equal(1238, page.Categories[0].Count);
    }

    [Fact]
    public void Maps_card_fields_and_viewer_state()
    {
        var hit = Assert.Single(Map(Json).Hits);
        Assert.Equal(577, hit.ModId);
        // uid + gameId are what make a card ACTIONABLE: uid keys the endorse/track mutations and the
        // detail query takes a numeric gameId. The browse document requested both while the mapper
        // silently dropped them, so every card looked clickable and did nothing — a document-text
        // assertion cannot catch that, only a mapping assertion can.
        Assert.Equal("26040386716225", hit.Uid);
        Assert.Equal(6063, hit.GameId);
        Assert.Equal("MapUnlocker", hit.Name);
        Assert.Equal(8930, hit.EndorsementCount);
        Assert.Equal(500000, hit.DownloadCount);
        Assert.Equal("1.2", hit.Version);
        Assert.Equal("Gameplay", hit.Category);
        Assert.StartsWith("https://staticdelivery.nexusmods.com/", hit.ThumbnailUrl);
        Assert.Equal(2026, hit.UpdatedAt!.Value.Year);
        Assert.True(hit.ViewerDownloaded);
        Assert.False(hit.ViewerEndorsed);
        Assert.True(hit.ViewerUpdateAvailable);
    }

    [Fact]
    public void Builds_the_mod_url_from_domain_and_id()
    {
        Assert.Equal("https://www.nexusmods.com/palworld/mods/577", Assert.Single(Map(Json).Hits).Url);
    }

    [Fact]
    public void Missing_or_null_fields_degrade_to_null_not_throw()
    {
        // Unauthenticated responses null the viewer fields; sparse mods omit optional fields entirely.
        var sparse = """
        { "data": { "mods": { "totalCount": 1, "nodes": [
            { "modId": 5, "name": "Bare", "game": { "domainName": "palworld" },
              "viewerDownloaded": null, "viewerEndorsed": null } ] } } }
        """;
        var hit = Assert.Single(Map(sparse).Hits);
        Assert.Equal("Bare", hit.Name);
        Assert.Null(hit.ThumbnailUrl);
        Assert.Null(hit.ViewerDownloaded);
        Assert.Null(hit.UpdatedAt);
        Assert.Empty(Map(sparse).Categories); // no facetsData -> no categories, no throw
    }

    [Fact]
    public void Malformed_shape_yields_an_empty_page()
    {
        Assert.Empty(Map("""{ "errors": [ { "message": "nope" } ] }""").Hits);
        Assert.Equal(0, Map("""{ "data": { } }""").TotalCount);
    }
}

// End-to-end IModCatalogBrowse tests — join CatalogQueryBuilder.Build + the shared SendAsync transport +
// MapBrowsePage. CaptureHost / FailingHost live in CaptureHost.cs (extracted from NexusCatalogTests so
// both suites share one stub instead of duplicating it).
public class BrowseCatalogAsyncTests
{
    [Fact]
    public async Task Browse_posts_the_built_document_and_returns_a_mapped_page()
    {
        var host = new CaptureHost(); // returns a canned empty-nodes ModPage body
        var src = new NexusModSource(host);
        var page = await ((IModCatalogBrowse)src).BrowseCatalogAsync(
            new CatalogQuery("palworld", Sort: CatalogSort.MostDownloaded, Category: "Gameplay"));

        Assert.NotNull(host.LastBody);
        // The sort + category tokens prove the request rode CatalogQueryBuilder's document, not some
        // other hand-rolled query.
        Assert.Contains("sort: [{ downloads: { direction: DESC } }]", host.LastBody);
        Assert.Contains("categoryName: { value: $category, op: EQUALS }", host.LastBody);
        // Adult exclusion travels on every catalog path, browse included.
        Assert.Contains("adultContent: { value: false, op: EQUALS }", host.LastBody);
        Assert.NotNull(page);
    }

    [Fact]
    public async Task Browse_never_throws_on_a_failed_request()
    {
        var src = new NexusModSource(new FailingHost()); // transport throws HttpRequestException
        var page = await ((IModCatalogBrowse)src).BrowseCatalogAsync(new CatalogQuery("palworld"));
        Assert.Empty(page.Hits);
        Assert.Equal(0, page.TotalCount);
    }

    [Fact]
    public async Task Search_and_catalog_paths_are_unaffected()
    {
        // The old interfaces still work — an older host may only know about them, and IModCatalogBrowse
        // must be purely additive.
        var host = new CaptureHost();
        var src = new NexusModSource(host);
        _ = await ((IModCatalog)src).SearchCatalogAsync("palworld", "minimap");
        Assert.Contains("adultContent", host.LastBody!);
    }
}
