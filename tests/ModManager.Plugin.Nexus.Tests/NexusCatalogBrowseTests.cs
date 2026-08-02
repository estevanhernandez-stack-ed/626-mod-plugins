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
