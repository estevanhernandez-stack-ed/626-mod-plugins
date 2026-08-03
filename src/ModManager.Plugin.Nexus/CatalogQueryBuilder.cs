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
    //
    // Phase 2: also requests uid + gameId (init-only additions to SourceSearchHit) — a card needs both
    // to open the detail dialog (BuildDetail below takes a numeric gameId, not a domain) and to act on
    // the mod (endorse/track key off uid, never modId). This is the ONLY change this task makes to the
    // browse document; SearchAsync/SearchCatalogAsync's node selections are untouched.
    //
    // NOTE: unlike the detail-query fields below, a flat top-level `gameId` on the Mod node was NOT one
    // of the tokens in the plan's "Live-verified GraphQL facts" list — it is inferred by symmetry with
    // the already-verified flat `modId`/`uid`. If the server rejects or silently omits it, the mapper's
    // tolerant Int() reader degrades SourceSearchHit.GameId to null (never throws) and only the
    // detail/action affordances that need it go dark — the storefront itself is unaffected. Worth a live
    // smoke check before shipping the card-click wiring (Task 6).
    private const string NodeFields =
        "modId uid gameId name summary author endorsements downloads version fileSize updatedAt thumbnailUrl " +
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

    // The detail node selection — LIVE-VERIFIED against api.nexusmods.com/v2/graphql on 2026-08-03
    // (palworld modId 577): modId uid name version author summary adultContent endorsements downloads
    // updatedAt pictureUrl thumbnailLargeUrl modCategory { name } uploader { name memberId } viewer*
    // description. modRequirements.nexusRequirements.nodes is FLAT (no nested modRequired object) —
    // { modId modName notes url externalRequirement }.
    //
    // dlcRequirements is a LIST of ModRequirementsDlc, and we select ONLY `notes`. Its `gameExpansion`
    // field returns an object type, so naming it without a sub-selection is a document-validation error
    // ("Field must have selections") — and GraphQL rejects the ENTIRE document, so asking for it made
    // every single detail fetch fail, not just the DLC part. This was caught by EXECUTING the document
    // against the live API; introspecting the type's field list (which is all that was done originally)
    // cannot reveal it. Any future addition here must be run for real before it ships.
    // NOTE: `game { domainName }` is NOT in the plan's live-verified field list either, but it is
    // requested here for the same reason as browse's flat `gameId` above: GetModDetailAsync(gameId,
    // modId) carries no domain string at all, and the detail response is otherwise domain-less, so the
    // mod's own page URL has no other source. It has since been EXECUTED against the live detail query
    // and confirmed to return `{"game":{"domainName":"palworld"}}`.
    //
    // Do NOT reason that an unrecognised field here would "degrade to null": an unknown or wrongly-shaped
    // field is a document-validation error, so the server rejects the WHOLE query and the surface goes
    // blank. There is no partial-success mode. Every field in this document must be run for real.
    private const string DetailFields =
        "modId uid name version author summary description adultContent " +
        "endorsements downloads updatedAt pictureUrl thumbnailLargeUrl " +
        "modCategory { name } uploader { name memberId } game { domainName } " +
        "viewerEndorsed viewerTracked viewerDownloaded " +
        "modRequirements { " +
        "nexusRequirements { totalCount nodes { modId modName notes url externalRequirement } } " +
        "dlcRequirements { notes } " +
        "}";

    /// <summary>
    /// Builds the single-mod detail document. <b>Both <c>$modId</c> and <c>$gameId</c> are declared
    /// <c>ID!</c>, NOT <c>Int!</c></b> — LIVE-VERIFIED 2026-08-03: declaring <c>Int!</c> is rejected by
    /// the server with <i>"Type mismatch on variable $m and argument modId (Int! / ID!)"</i>. Both
    /// values still ride as JSON-numeric variables (GraphQL's <c>ID</c> scalar accepts a number or a
    /// string on the wire); only the declared TYPE token in the document text changes.
    /// <paramref name="gameId"/> is the NUMERIC Nexus game id, not the domain slug — the <c>mod(...)</c>
    /// query takes an id, unlike every other query in this file which takes <c>gameDomainName</c>.
    /// </summary>
    internal static Built BuildDetail(int gameId, int modId)
    {
        var vars = new Dictionary<string, object?> { ["modId"] = modId, ["gameId"] = gameId };
        var doc =
            "query Detail($modId: ID!, $gameId: ID!) { " +
            $"mod(modId: $modId, gameId: $gameId) {{ {DetailFields} }} }}";
        return new Built(doc, vars);
    }
}
