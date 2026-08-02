using ModManager.Plugins.Abstractions;

namespace ModManager.Plugin.Nexus;

/// <summary>
/// Builds the GraphQL v2 browse document + variables for a <see cref="CatalogQuery"/>. Pure and
/// HTTP-free so the exact query shape is unit-testable.
///
/// <para>Every token below was LIVE-VERIFIED against api.nexusmods.com/v2/graphql on 2026-08-02:
/// <c>ModsSort</c> exposes endorsements/downloads/updatedAt/createdAt as
/// <c>BaseSortValue { direction: SortDirection! }</c>; <c>ModsFilter.categoryName</c> takes a
/// <c>BaseFilterValue { value, op }</c> (proven: palworld 2725 -> 1238 for "Gameplay"); paging via
/// <c>offset</c>/<c>count</c> with <c>totalCount</c>; and <c>facets: { categoryName: [] }</c> returns
/// <c>facetsData.categoryName</c> as a name->count map. NOTE the root <c>categories(gameId:)</c> query
/// returns COLLECTION categories, not mod categories — facets are the only correct source.</para>
///
/// <para>Security/robustness: user-supplied text and category ALWAYS ride as JSON variables, never
/// spliced into the document. Sort tokens come from a closed enum. GraphQL rejects declared-but-unused
/// variables, so the declaration list is built dynamically.</para>
/// </summary>
internal static class CatalogQueryBuilder
{
    internal readonly record struct Built(string Document, Dictionary<string, object?> Variables);

    // The node selection — card fields + per-user viewer state. viewer* return null (not an error) when
    // the request is unauthenticated, so they are always safe to request.
    private const string NodeFields =
        "modId name summary author endorsements downloads version fileSize updatedAt thumbnailUrl " +
        "modCategory { name } game { domainName } " +
        "viewerDownloaded viewerEndorsed viewerUpdateAvailable viewerTracked";

    internal static Built Build(CatalogQuery query)
    {
        var hasText = !string.IsNullOrWhiteSpace(query.Text);
        var hasCategory = !string.IsNullOrWhiteSpace(query.Category);

        var vars = new Dictionary<string, object?>
        {
            ["domain"] = query.GameDomain,
            ["offset"] = query.Offset,
            ["count"] = query.Count,
        };

        var decls = new List<string> { "$domain: String!", "$offset: Int", "$count: Int" };
        var filters = new List<string>
        {
            "gameDomainName: { value: $domain, op: EQUALS }",
            "adultContent: { value: false, op: EQUALS }",
        };

        if (hasText)
        {
            // NON-NULL ($name: String!) — the filter argument is String!, and a nullable variable is
            // rejected with "Nullability mismatch on variable $name". Live-caught 2026-08-02: with
            // `String` every text search failed server-side and (per the swallow-errors read-path law)
            // surfaced as a silently empty result set. We only declare it when we have a value.
            decls.Add("$name: String!");
            filters.Add("name: { value: $name, op: WILDCARD }");
            vars["name"] = query.Text!.Trim();
        }

        if (hasCategory)
        {
            decls.Add("$category: String!"); // non-null, same reason as $name above
            filters.Add("categoryName: { value: $category, op: EQUALS }");
            vars["category"] = query.Category!.Trim();
        }

        // Relevance rule: a text search under the default view uses Nexus relevance (no sort argument)
        // so an exact match is not buried by popularity. Any explicit view sorts even with text.
        var sortArg = hasText && query.Sort == CatalogSort.MostEndorsed ? "" : $"{SortFragment(query.Sort)}, ";

        var doc =
            $"query Browse({string.Join(", ", decls)}) {{ " +
            $"mods(filter: {{ {string.Join(", ", filters)} }}, " +
            $"facets: {{ categoryName: [] }}, " +
            $"{sortArg}offset: $offset, count: $count) {{ " +
            $"totalCount facetsData nodes {{ {NodeFields} }} }} }}";

        return new Built(doc, vars);
    }

    private static string SortFragment(CatalogSort sort) => sort switch
    {
        CatalogSort.MostDownloaded => "sort: [{ downloads: { direction: DESC } }]",
        CatalogSort.RecentlyUpdated => "sort: [{ updatedAt: { direction: DESC } }]",
        CatalogSort.RecentlyAdded => "sort: [{ createdAt: { direction: DESC } }]",
        _ => "sort: [{ endorsements: { direction: DESC } }]",
    };
}
