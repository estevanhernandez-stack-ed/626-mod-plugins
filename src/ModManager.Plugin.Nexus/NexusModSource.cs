using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using ModManager.Plugins.Abstractions;

namespace ModManager.Plugin.Nexus;

/// <summary>
/// The Nexus mod source as a host plugin: a LEAN re-implementation of just the four
/// <see cref="IModSource"/> operations (identify / metadata / update / endorse) over the Nexus v1
/// REST API, mapping responses onto the Abstractions DTOs. It references ONLY
/// <c>ModManager.Plugins.Abstractions</c> + the BCL — never <c>ModManager.Core</c>.
///
/// <para>Endpoints/headers reconciled from Core's <c>NexusClient</c> / <c>NexusRequests</c> /
/// <c>NexusEndorse</c> (the reference implementation that stays in Core for the scan-time identify
/// path until B2). This is a deliberate, temporary second Nexus code path.</para>
///
/// <para>Operating law #2: the plugin never touches a credential. Every request is sent through
/// <see cref="IAuthorizedSend"/> when the host implements it (Abstractions 0.11.0+) — the plugin builds
/// an unauthenticated <see cref="HttpRequestMessage"/> and the host attaches the OAuth bearer + sends it
/// server-side; the plugin never reads or holds a token. For a pre-OAuth host that doesn't implement
/// <see cref="IAuthorizedSend"/>, <see cref="SendAsync"/> falls back to the legacy per-call
/// <c>host.GetCredential("nexus")</c> lookup, attached to that one request and discarded — same as
/// before this migration.</para>
/// </summary>
public sealed class NexusModSource : IModSource, IModTextSearch, IModCatalog, IModCatalogBrowse, IModCatalogDetail, IModCatalogActions
{
    /// <summary>The Nexus v1 API base. Same host Core's <c>NexusRequests.Base</c> targets.</summary>
    private const string Base = "https://api.nexusmods.com";

    /// <summary>The Nexus-ToS application identity headers — sent on every request (mirrors Core).</summary>
    private const string ApplicationName = "626-mod-launcher";
    private const string DefaultAppVersion = "0.0.0";

    private const int TooManyRequests = 429;

    private readonly IPluginHostServices _host;
    private readonly IAuthorizedSend? _authorized;
    private readonly HttpClient _http;
    private readonly string _appVersion;

    /// <summary>Per-domain category dictionary (category_id -> name), fetched once per game from the
    /// game-info endpoint and cached for the session. Restores the category-label enrichment Core's
    /// <c>NexusClient</c> used to provide (the lean B1 re-implementation had dropped it).</summary>
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, IReadOnlyDictionary<int, string>> _categoryCache = new();

    private static readonly IReadOnlyDictionary<int, string> EmptyCategories = new Dictionary<int, string>();

    /// <param name="host">The host services the launcher hands every plugin. <see cref="IAuthorizedSend"/>
    /// is feature-detected via a type check (<c>host as IAuthorizedSend</c>) — present on OAuth-capable
    /// hosts (0.11.0+), absent (falling back to legacy per-call <c>GetCredential</c>) on older ones.</param>
    public NexusModSource(IPluginHostServices host)
    {
        _host = host;
        _authorized = host as IAuthorizedSend;
        _http = host.HttpClient;
        _appVersion = string.IsNullOrEmpty(host.AppVersion) ? DefaultAppVersion : host.AppVersion;
    }

    public string Id => "nexus";

    /// <summary>Nexus identifies the user — every call carries the personal key.</summary>
    public bool RequiresApiKey => true;

    /// <summary>
    /// md5 file lookup: <c>GET /v1/games/{domain}/mods/md5_search/{md5}.json</c>. The body is an array
    /// of <c>{ mod, file_details }</c>; take the first, read <c>mod.mod_id</c> + the installed-file
    /// version (which beats the mod-level version) for the <see cref="SourceModRef"/>, and map the full
    /// identity/credit metadata off the same mod object (mirrors Core's <c>MapMd5Response</c> →
    /// <c>MapMod</c>). One md5 call yields id + full metadata, matching today's <c>NexusMd5Match</c>.
    /// 404 / empty / wrong-shape → null (not-found is the normal path for an unknown hash).
    /// </summary>
    public async Task<SourceIdentifyResult?> IdentifyByHashAsync(string gameDomain, string md5)
    {
        var url = $"{Base}/v1/games/{gameDomain}/mods/md5_search/{md5}.json";
        using var res = await SendAsync(HttpMethod.Get, url);
        if (res.StatusCode == HttpStatusCode.NotFound) return null;
        if (!res.IsSuccessStatusCode) return null; // identify is best-effort — never throw on the read path

        using var doc = await ParseAsync(res);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Array) return null;

        foreach (var el in root.EnumerateArray())
        {
            // Per-element shape guards SKIP (continue), never abort: a malformed leading element must not
            // sink an identify whose valid match sits later in the array.
            if (el.ValueKind != JsonValueKind.Object
                || !el.TryGetProperty("mod", out var mod) || mod.ValueKind != JsonValueKind.Object)
                continue;

            var modId = Int(mod, "mod_id");
            if (modId is null) continue;

            // The installed-file version + file id come off file_details; the installed-file version
            // wins over the mod-level version (matches Core's MapMd5Response).
            string? version = Str(mod, "version");
            int? fileId = null;
            if (el.TryGetProperty("file_details", out var fd) && fd.ValueKind == JsonValueKind.Object)
            {
                fileId = Int(fd, "file_id");
                var fileVersion = Str(fd, "version");
                if (fileVersion is not null) version = fileVersion;
            }

            var modRef = new SourceModRef(SourceId: Id, GameDomain: gameDomain, ModId: modId.Value, Version: version ?? "");
            var categories = await GetCategoriesAsync(gameDomain);
            var metadata = MapMod(gameDomain, mod, fileId, latestVersion: Str(mod, "version"), categories);
            return new SourceIdentifyResult(modRef, metadata);
        }
        return null;
    }

    /// <summary>
    /// Per-mod metadata: <c>GET /v1/games/{domain}/mods/{modId}.json</c> (the root IS the mod object).
    /// Maps live stats + the reported upstream version.
    ///
    /// <para><b>Endorsed is ALWAYS null.</b> The per-mod endpoint carries no per-user endorse state —
    /// that state is owned by the bulk endorsements sweep (a different endpoint). Returning
    /// <c>false</c> here would let a stats refresh wipe the user's filled heart, so this returns
    /// <c>Endorsed: null</c> and the mapper preserves the persisted value. This is the heart-wipe guard
    /// the contract is built around.</para>
    /// </summary>
    public async Task<SourceModMetadata?> FetchMetadataAsync(SourceModRef modRef)
    {
        var url = $"{Base}/v1/games/{modRef.GameDomain}/mods/{modRef.ModId}.json";
        using var res = await SendAsync(HttpMethod.Get, url);
        if (!res.IsSuccessStatusCode) return null;

        using var doc = await ParseAsync(res);
        var mod = doc.RootElement;
        if (mod.ValueKind != JsonValueKind.Object) return null;

        // Full identity/credit metadata off the per-mod object. No file_details here, so NexusFileId
        // stays null; Endorsed stays null (the heart-wipe guard — see below).
        var categories = await GetCategoriesAsync(modRef.GameDomain);
        return MapMod(gameDomain: modRef.GameDomain, mod, fileId: null, latestVersion: Str(mod, "version"), categories);
    }

    /// <summary>
    /// Map a Nexus mod JSON object to the grown <see cref="SourceModMetadata"/> — the identity/credit
    /// fields md5-identify and per-mod fetch both produce. Mirrors Core's <c>NexusRequests.MapMod</c>
    /// (same Nexus field names, same constructed mod URL). <c>Category</c> is resolved from the per-domain
    /// dictionary the caller passes in (<see cref="GetCategoriesAsync"/>) — an unknown id or an empty dict
    /// leaves it null. <paramref name="latestVersion"/> is the upstream version reported by
    /// the mod object (the installed-file version, when known, is carried on the ref, not here).
    ///
    /// <para><b>Endorsed is ALWAYS null.</b> Neither md5_search nor the per-mod endpoint carries
    /// per-user endorse state — that state is owned by the bulk endorsements sweep (a different
    /// endpoint). Returning <c>false</c> here would let a stats/identify refresh wipe the user's filled
    /// heart, so this returns <c>Endorsed: null</c> and the mapper preserves the persisted value. This
    /// is the heart-wipe guard the contract is built around.</para>
    /// </summary>
    private static SourceModMetadata MapMod(string gameDomain, JsonElement mod, int? fileId, string? latestVersion,
        IReadOnlyDictionary<int, string> categories)
    {
        var modId = Int(mod, "mod_id");
        var categoryId = Int(mod, "category_id");
        string? category = null;
        if (categoryId.HasValue) categories.TryGetValue(categoryId.Value, out category);
        return new SourceModMetadata(
            Endorsements: Int(mod, "endorsement_count"),
            Downloads: Long(mod, "mod_downloads"),
            LatestVersion: latestVersion,
            Available: BoolN(mod, "available"),
            Endorsed: null, // no user-endorse state on these endpoints — NEVER false, never wipes the heart
            Title: Str(mod, "name"),
            Description: Str(mod, "summary"),
            Author: Str(mod, "author") ?? Str(mod, "uploaded_by"),
            AuthorUrl: Str(mod, "uploaded_users_profile_url"),
            ImageUrl: Str(mod, "picture_url"),
            ModUrl: modId.HasValue ? $"https://www.nexusmods.com/{gameDomain}/mods/{modId.Value}" : null,
            Category: category, // resolved category_id -> name via the per-domain dict (null when unknown or unavailable)
            ContainsAdultContent: BoolN(mod, "contains_adult_content"),
            NexusFileId: fileId);
    }

    /// <summary>
    /// The per-domain category dictionary (category_id -> name), fetched once per game from
    /// <c>GET /v1/games/{domain}.json</c> and cached for the session. Best-effort: a non-2xx, malformed,
    /// or offline game-info fetch caches + returns an empty dict so a Nexus identify simply leaves
    /// <c>Category</c> null — it never throws and never re-fetches a failed domain (one game-info call per
    /// domain per session bounds the cost). Restores the category-label enrichment Core's
    /// <c>NexusClient</c> resolved before the extraction.
    /// </summary>
    private async Task<IReadOnlyDictionary<int, string>> GetCategoriesAsync(string gameDomain)
    {
        if (_categoryCache.TryGetValue(gameDomain, out var cached)) return cached;

        IReadOnlyDictionary<int, string> dict = EmptyCategories;
        try
        {
            var url = $"{Base}/v1/games/{gameDomain}.json";
            using var res = await SendAsync(HttpMethod.Get, url);
            if (res.IsSuccessStatusCode)
            {
                using var doc = await ParseAsync(res);
                dict = MapCategories(doc.RootElement);
            }
        }
        catch (HttpRequestException) { /* offline / DNS / TLS — categories are cosmetic, never break identify */ }
        catch (JsonException) { /* malformed game-info body */ }
        catch (OperationCanceledException) { /* HttpClient timeout / cancellation — categories are cosmetic, never abort the identify scan (TaskCanceledException derives from this) */ }

        _categoryCache[gameDomain] = dict; // cache the result (incl. empty) — one game-info fetch per domain per session
        return dict;
    }

    /// <summary>
    /// Read the <c>categories</c> array from a Nexus game-info body (<c>GET /v1/games/{domain}.json</c>)
    /// into a category_id -> name dict. Entries missing <c>category_id</c> or <c>name</c> are skipped; a
    /// non-object or array-less body yields an empty dict (never throws). Mirrors Core's deleted
    /// <c>NexusRequests.MapCategories</c>.
    /// </summary>
    private static IReadOnlyDictionary<int, string> MapCategories(JsonElement gameJson)
    {
        var dict = new Dictionary<int, string>();
        if (gameJson.ValueKind != JsonValueKind.Object) return dict;
        if (!gameJson.TryGetProperty("categories", out var arr) || arr.ValueKind != JsonValueKind.Array) return dict;

        foreach (var entry in arr.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;
            var id = Int(entry, "category_id");
            var name = Str(entry, "name");
            if (id.HasValue && name != null) dict[id.Value] = name;
        }
        return dict;
    }

    /// <summary>
    /// "Is a newer version available?" — fetches the per-mod metadata and applies Core's exact
    /// comparison: an update exists when the source reports a version that differs from the installed
    /// one (<c>latest is not null &amp;&amp; latest != installed</c>; string inequality, not semver —
    /// mirrors <c>NexusRefresh</c>). A failed/empty fetch reports "no update" rather than throwing.
    /// </summary>
    public async Task<bool> IsUpdateAvailableAsync(SourceModRef modRef, string installedVersion)
    {
        var meta = await FetchMetadataAsync(modRef);
        var latest = meta?.LatestVersion;
        return latest is not null && latest != installedVersion;
    }

    /// <summary>
    /// Endorse / abstain: <c>POST /v1/games/{domain}/mods/{modId}/{endorse|abstain}.json</c> with body
    /// <c>{"Version": version}</c>. A 2xx reads the new <c>status</c> and reports
    /// <c>NowEndorsed = status == "Endorsed"</c>. Any non-2xx (the precondition refusals, a 429, etc.)
    /// degrades to <c>Refused = true</c> with a friendly message — it NEVER throws on this write path.
    /// </summary>
    public async Task<EndorseResult> SetEndorsedAsync(SourceModRef modRef, bool endorsed)
    {
        var segment = endorsed ? "endorse" : "abstain";
        var url = $"{Base}/v1/games/{modRef.GameDomain}/mods/{modRef.ModId}/{segment}.json";
        var body = JsonSerializer.Serialize(new Dictionary<string, string> { ["Version"] = modRef.Version });

        HttpResponseMessage res;
        try
        {
            res = await SendAsync(HttpMethod.Post, url, body);
        }
        catch (HttpRequestException ex)
        {
            // Network-level failure (offline, DNS, TLS) — degrade, don't throw.
            return new EndorseResult(Ok: false, Refused: true, Message: $"Couldn't reach Nexus ({ex.Message}).", NowEndorsed: null);
        }

        try
        {
            var bodyText = await res.Content.ReadAsStringAsync();

            if (res.IsSuccessStatusCode)
            {
                var status = TryReadStringProperty(bodyText, "status");
                var nowEndorsed = string.Equals(status, "Endorsed", StringComparison.Ordinal);
                return new EndorseResult(Ok: true, Refused: false, Message: null, NowEndorsed: nowEndorsed);
            }

            // 429 and 4xx preconditions both degrade to a friendly refusal — never a throw.
            var rawMessage = TryReadStringProperty(bodyText, "message");
            var friendly = rawMessage is not null
                ? FriendlyRefusal(rawMessage)
                : (int)res.StatusCode == TooManyRequests
                    ? "Nexus is rate-limiting endorsements right now — try again in a bit."
                    : $"Nexus declined the endorsement ({(int)res.StatusCode}).";
            return new EndorseResult(Ok: false, Refused: true, Message: friendly, NowEndorsed: null);
        }
        finally
        {
            res.Dispose();
        }
    }

    /// <summary>
    /// Bulk current-user endorse state across all games: <c>GET /v1/user/endorsements.json</c>. The body
    /// is an array of <c>{ mod_id, domain_name, status }</c>; one cheap call returns the whole library's
    /// hearts (mirrors Core's <c>NexusRequests.MapUserEndorsements</c>). Entries missing
    /// <c>mod_id</c>/<c>domain_name</c>/<c>status</c> are skipped; a non-array body yields an empty list.
    /// HTTP 429 throws <see cref="SourceRateLimitException"/> so a bulk sweep can stop and report partial
    /// progress; any other non-2xx yields an empty list (best-effort sync — a failed read never throws).
    /// </summary>
    public async Task<IReadOnlyList<SourceEndorsement>> GetUserEndorsementsAsync()
    {
        var url = $"{Base}/v1/user/endorsements.json";
        using var res = await SendAsync(HttpMethod.Get, url);
        ThrowIfRateLimited(res);
        if (!res.IsSuccessStatusCode) return Array.Empty<SourceEndorsement>();

        using var doc = await ParseAsync(res);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Array) return Array.Empty<SourceEndorsement>();

        var list = new List<SourceEndorsement>();
        foreach (var el in root.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            var modId = Int(el, "mod_id");
            var domain = Str(el, "domain_name");
            var status = Str(el, "status");
            if (!modId.HasValue || domain is null || status is null) continue;
            list.Add(new SourceEndorsement(modId.Value, domain, status));
        }
        return list;
    }

    /// <summary>
    /// Recently-updated mods for a game in a fixed window:
    /// <c>GET /v1/games/{domain}/mods/updated.json?period={period}</c> where <paramref name="period"/>
    /// is one of Nexus's fixed windows ("1d"/"1w"/"1m"). The body is an array of
    /// <c>{ mod_id, latest_file_update, latest_mod_activity }</c> (unix seconds); maps
    /// <c>mod_id</c> + <c>latest_file_update</c> (mirrors Core's <c>NexusRequests.MapUpdatedResponse</c>).
    /// Entries missing <c>mod_id</c> are skipped; a non-array body yields an empty list. HTTP 429 throws
    /// <see cref="SourceRateLimitException"/> so the windowed poll can leave its stamp unwritten; any
    /// other non-2xx yields an empty list.
    /// </summary>
    public async Task<IReadOnlyList<SourceUpdateEntry>> GetRecentlyUpdatedAsync(string gameDomain, string period)
    {
        var url = $"{Base}/v1/games/{gameDomain}/mods/updated.json?period={period}";
        using var res = await SendAsync(HttpMethod.Get, url);
        ThrowIfRateLimited(res);
        if (!res.IsSuccessStatusCode) return Array.Empty<SourceUpdateEntry>();

        using var doc = await ParseAsync(res);
        var root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Array) return Array.Empty<SourceUpdateEntry>();

        var list = new List<SourceUpdateEntry>();
        foreach (var el in root.EnumerateArray())
        {
            if (el.ValueKind != JsonValueKind.Object) continue;
            var modId = Int(el, "mod_id");
            if (!modId.HasValue) continue;
            list.Add(new SourceUpdateEntry(modId.Value, Long(el, "latest_file_update") ?? 0L));
        }
        return list;
    }

    /// <summary>
    /// The GraphQL v2 text-search document (verified live against the real endpoint, 2026-07-01 —
    /// see the task-4 report). Variables form so the user-typed query and the domain ride as JSON
    /// values, never spliced into the document. WILDCARD on <c>name</c> matches substrings/phrases
    /// (a query like "Zipliner 1" still finds "Zipliner 1.9.0 — ..." because the digit appears in
    /// the name; a token absent from every name degrades to zero nodes, never an error).
    /// </summary>
    private const string SearchQuery =
        "query Search($name: String!, $domain: String!) { mods(filter: { name: { value: $name, op: WILDCARD }, gameDomainName: { value: $domain, op: EQUALS } }, count: 10) { nodes { modId name summary author endorsements game { domainName } } } }";

    /// <summary>
    /// Name search for a game domain: <c>POST /v2/graphql</c> with the verified <see cref="SearchQuery"/>
    /// document (the GraphQL v2 API — the v1 REST surface has no text search). Works unauthenticated,
    /// but the request rides the same <see cref="SendAsync"/> pattern as every other call, so the
    /// per-call apikey + Nexus-ToS identity headers attach when present.
    ///
    /// <para>Read-path law: best-effort, NEVER throws. Offline / timeout / non-2xx / GraphQL
    /// <c>errors</c> body / malformed JSON / empty nodes all yield an empty list — a failed search
    /// must never sink the identify pass it feeds (mirrors <see cref="GetCategoriesAsync"/>).</para>
    ///
    /// <para>Mapping: <c>modId</c> + <c>name</c> are required per node (shape guards SKIP, never
    /// abort); <c>author</c> is the flat credit string; the hit's domain prefers the response's
    /// <c>game.domainName</c> and falls back to the requested domain; the page URL is derived as
    /// <c>https://www.nexusmods.com/{domain}/mods/{modId}</c> (same construction as
    /// <see cref="MapMod"/> — the v2 schema exposes no page-url field).</para>
    /// </summary>
    public async Task<IReadOnlyList<SourceSearchHit>> SearchAsync(string gameDomain, string query)
    {
        try
        {
            var body = JsonSerializer.Serialize(new
            {
                query = SearchQuery,
                variables = new { name = query, domain = gameDomain },
            });

            using var res = await SendAsync(HttpMethod.Post, $"{Base}/v2/graphql", body);
            if (!res.IsSuccessStatusCode) return Array.Empty<SourceSearchHit>();

            using var doc = await ParseAsync(res);
            var root = doc.RootElement;
            // GraphQL failures come back as 200 + { "errors": [...] } with data null/absent — the
            // shape walk below treats any missing link as "no hits" rather than an error.
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
                || !data.TryGetProperty("mods", out var mods) || mods.ValueKind != JsonValueKind.Object
                || !mods.TryGetProperty("nodes", out var nodes) || nodes.ValueKind != JsonValueKind.Array)
                return Array.Empty<SourceSearchHit>();

            var hits = new List<SourceSearchHit>();
            foreach (var node in nodes.EnumerateArray())
            {
                if (node.ValueKind != JsonValueKind.Object) continue;
                var modId = Int(node, "modId");
                var name = Str(node, "name");
                if (modId is null || name is null) continue; // per-node guards SKIP, never abort

                string? domain = null;
                if (node.TryGetProperty("game", out var game) && game.ValueKind == JsonValueKind.Object)
                    domain = Str(game, "domainName");
                domain ??= gameDomain;

                hits.Add(new SourceSearchHit(
                    GameDomain: domain,
                    ModId: modId.Value,
                    Name: name,
                    Author: Str(node, "author"),
                    Summary: Str(node, "summary"),
                    EndorsementCount: Int(node, "endorsements"),
                    Url: $"https://www.nexusmods.com/{domain}/mods/{modId.Value}"));
            }
            return hits;
        }
        catch (HttpRequestException) { /* offline / DNS / TLS — search is best-effort */ }
        catch (JsonException) { /* malformed response body */ }
        catch (OperationCanceledException) { /* HttpClient timeout / cancellation (TaskCanceledException derives from this) */ }
        return Array.Empty<SourceSearchHit>();
    }

    /// <summary>
    /// The GraphQL v2 catalog-search document — the same mods-search shape as <see cref="SearchQuery"/>
    /// plus a server-side adult-content exclusion. The <c>adultContent: { value: false, op: EQUALS }</c>
    /// filter was LIVE-VERIFIED against <c>api.nexusmods.com/v2/graphql</c> on 2026-08-02: introspection
    /// confirmed <c>ModsFilter.adultContent</c> takes a <c>BooleanFilterValue { value: Boolean!, op:
    /// FilterComparisonOperator }</c>, and running the filter on <c>skyrimspecialedition</c> dropped
    /// <c>totalCount</c> 3974 → 898 with every returned node reporting <c>adultContent=false</c> — the
    /// exclusion happens on the SERVER, so the launcher never receives (and never has to age-gate) adult
    /// mods. Guessing the field here would be silently ignored and return UNFILTERED results, so the token
    /// is pinned by a test (<c>NexusCatalogTests</c>).
    ///
    /// <para>Same variables form as <see cref="SearchQuery"/> — the user text + domain ride as JSON
    /// variable values, never spliced into the document.</para>
    /// </summary>
    private const string CatalogQuery =
        "query Catalog($name: String!, $domain: String!) { mods(filter: { name: { value: $name, op: WILDCARD }, gameDomainName: { value: $domain, op: EQUALS }, adultContent: { value: false, op: EQUALS } }, count: 10) { nodes { modId name summary author endorsements game { domainName } } } }";

    /// <summary>
    /// The default catalog LISTING document — used when Browse Nexus opens with NO search term, so the
    /// catalog is populated on open instead of empty-until-you-type. Same server-side adult exclusion as
    /// <see cref="CatalogQuery"/> but with NO name filter and ordered by endorsements DESC, so the game's
    /// most-endorsed (proven/essential) mods surface first.
    ///
    /// <para>LIVE-VERIFIED against <c>api.nexusmods.com/v2/graphql</c> on 2026-08-02: introspection confirmed
    /// <c>ModsSort.endorsements</c> is a <c>BaseSortValue { direction: SortDirection! }</c>, <c>SortDirection</c>
    /// is <c>ASC | DESC</c>, and <c>mods(sort: [ModsSort!])</c> takes a list; running this document for
    /// <c>palworld</c> returned nodes in descending endorsement order (MapUnlocker 8929, Pal Analyzer 7562,
    /// Carry weight increase 6223, ...; totalCount 2725) with every node <c>adultContent=false</c>. Guessing
    /// the sort field would be silently ignored (unsorted results), so the tokens are pinned by
    /// <c>NexusCatalogTests</c>. Text search keeps <see cref="CatalogQuery"/> (relevance order) — only the
    /// empty-query default view is endorsement-sorted.</para>
    /// </summary>
    private const string CatalogListingQuery =
        "query CatalogListing($domain: String!) { mods(filter: { gameDomainName: { value: $domain, op: EQUALS }, adultContent: { value: false, op: EQUALS } }, sort: [{ endorsements: { direction: DESC } }], count: 20) { nodes { modId name summary author endorsements game { domainName } } } }";

    /// <summary>
    /// Catalog browse for in-app discovery: <c>POST /v2/graphql</c> with the adult-excluded
    /// <see cref="CatalogQuery"/> document. Identical transport (<see cref="SendAsync"/>) and node→hit
    /// mapping (<see cref="MapSearchNodes"/>) to <see cref="SearchAsync"/> — the ONLY difference is the
    /// query document carries the server-side adult filter, so the returned <see cref="SourceSearchHit"/>
    /// list is adult-free without any client-side scrub.
    ///
    /// <para>Distinct from <see cref="SearchAsync"/> (IModTextSearch), which stays UNFILTERED so it can
    /// identify the user's own already-downloaded files. Read-path law: best-effort, NEVER throws —
    /// offline / timeout / non-2xx / GraphQL <c>errors</c> body / malformed JSON / empty nodes all yield
    /// an empty list (mirrors <see cref="SearchAsync"/>).</para>
    /// </summary>
    public async Task<IReadOnlyList<SourceSearchHit>> SearchCatalogAsync(string gameDomain, string query)
    {
        try
        {
            // Blank query = the default catalog view: the game's most-endorsed mods (no name filter,
            // endorsements DESC). A typed query uses the name-search document (relevance order).
            var body = string.IsNullOrWhiteSpace(query)
                ? JsonSerializer.Serialize(new
                {
                    query = CatalogListingQuery,
                    variables = new { domain = gameDomain },
                })
                : JsonSerializer.Serialize(new
                {
                    query = CatalogQuery,
                    variables = new { name = query, domain = gameDomain },
                });

            using var res = await SendAsync(HttpMethod.Post, $"{Base}/v2/graphql", body);
            if (!res.IsSuccessStatusCode) return Array.Empty<SourceSearchHit>();

            using var doc = await ParseAsync(res);
            return MapSearchNodes(doc.RootElement, gameDomain);
        }
        catch (HttpRequestException) { /* offline / DNS / TLS — catalog is best-effort */ }
        catch (JsonException) { /* malformed response body */ }
        catch (OperationCanceledException) { /* HttpClient timeout / cancellation (TaskCanceledException derives from this) */ }
        return Array.Empty<SourceSearchHit>();
    }

    /// <summary>
    /// Phase 1 catalog browse: one GraphQL call carrying sort + optional category + paging + facets +
    /// per-user <c>viewer*</c> state, built by <see cref="CatalogQueryBuilder.Build"/> and mapped by
    /// <see cref="MapBrowsePage"/>. Routed through the SAME shared <see cref="SendAsync"/> transport as
    /// every other call on this class — that is what makes the <c>viewer*</c> fields populate for the
    /// signed-in user: when the host implements <see cref="IAuthorizedSend"/>, <see cref="SendAsync"/>
    /// hands the request to the host, which stamps the OAuth bearer server-side before sending (the
    /// plugin itself never sees or holds the token, per operating law #2 — same guarantee the endorse
    /// flow already proved).
    ///
    /// <para>Read-path law: NEVER throws. Offline / non-2xx / GraphQL <c>errors</c> body / malformed JSON
    /// / timeout all degrade to <see cref="CatalogPage.Empty"/> — a broken browse must never crash the
    /// storefront view, only show it empty. Adult content is excluded server-side on every query
    /// (<see cref="CatalogQueryBuilder"/> always emits the filter; this method never bypasses it).</para>
    /// </summary>
    public async Task<CatalogPage> BrowseCatalogAsync(CatalogQuery query)
    {
        try
        {
            var built = CatalogQueryBuilder.Build(query);
            var body = JsonSerializer.Serialize(new { query = built.Document, variables = built.Variables });

            using var res = await SendAsync(HttpMethod.Post, $"{Base}/v2/graphql", body);
            if (!res.IsSuccessStatusCode) return CatalogPage.Empty;

            using var doc = await ParseAsync(res);
            return MapBrowsePage(doc.RootElement, query.GameDomain);
        }
        catch (HttpRequestException) { /* offline / DNS / TLS */ }
        catch (JsonException) { /* malformed body */ }
        catch (OperationCanceledException) { /* timeout / cancellation */ }
        return CatalogPage.Empty;
    }

    /// <summary>
    /// Map a GraphQL v2 mods-search response root (<c>{ data: { mods: { nodes: [...] } } }</c>) onto the
    /// <see cref="SourceSearchHit"/> list. Shared by the catalog path; mirrors the inline walk in
    /// <see cref="SearchAsync"/> exactly (that inline copy is left byte-for-byte to keep the loose-identify
    /// path provably untouched). Any missing link in the shape yields an empty list; per-node shape guards
    /// SKIP (never abort); the hit's domain prefers the response's <c>game.domainName</c> and falls back to
    /// the requested domain; the page URL is derived (the v2 schema exposes no page-url field).
    /// </summary>
    private static IReadOnlyList<SourceSearchHit> MapSearchNodes(JsonElement root, string gameDomain)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("mods", out var mods) || mods.ValueKind != JsonValueKind.Object
            || !mods.TryGetProperty("nodes", out var nodes) || nodes.ValueKind != JsonValueKind.Array)
            return Array.Empty<SourceSearchHit>();

        var hits = new List<SourceSearchHit>();
        foreach (var node in nodes.EnumerateArray())
        {
            if (node.ValueKind != JsonValueKind.Object) continue;
            var modId = Int(node, "modId");
            var name = Str(node, "name");
            if (modId is null || name is null) continue; // per-node guards SKIP, never abort

            string? domain = null;
            if (node.TryGetProperty("game", out var game) && game.ValueKind == JsonValueKind.Object)
                domain = Str(game, "domainName");
            domain ??= gameDomain;

            hits.Add(new SourceSearchHit(
                GameDomain: domain,
                ModId: modId.Value,
                Name: name,
                Author: Str(node, "author"),
                Summary: Str(node, "summary"),
                EndorsementCount: Int(node, "endorsements"),
                Url: $"https://www.nexusmods.com/{domain}/mods/{modId.Value}"));
        }
        return hits;
    }

    /// <summary>Test seam for <see cref="MapBrowsePage"/> (the mapper is pure; this keeps the test from
    /// needing HTTP) — used by Task 4's <c>BrowseCatalogAsync</c> implementation.</summary>
    internal static CatalogPage MapBrowsePageForTests(JsonElement root, string gameDomain)
        => MapBrowsePage(root, gameDomain);

    /// <summary>
    /// Map a Phase 1 browse response (<c>{ data: { mods: { totalCount, facetsData, nodes } } }</c>) onto a
    /// <see cref="CatalogPage"/>. Defensive at every level — mirrors <see cref="MapSearchNodes"/>'s shape-guard
    /// style: a missing/renamed/wrong-kind field anywhere yields an empty page or a null property, NEVER a
    /// throw (read-path law). Categories come ONLY from <c>facetsData.categoryName</c> (a name-&gt;count map) —
    /// the only correct mod-category source (the root <c>categories(gameId:)</c> query returns COLLECTION
    /// categories, live-verified 2026-08-02) — ordered by count descending so the filter dropdown leads with
    /// the biggest buckets. <c>viewer*</c> fields are read via <see cref="BoolN"/> so an explicit
    /// <c>null</c> (unauthenticated / unknown) is preserved rather than coerced to <c>false</c>.
    /// </summary>
    private static CatalogPage MapBrowsePage(JsonElement root, string gameDomain)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("mods", out var mods) || mods.ValueKind != JsonValueKind.Object)
            return CatalogPage.Empty;

        // TryGetInt32, not GetInt32: a JSON number that doesn't fit an Int32 (or isn't integral) throws
        // FormatException, which is NOT in BrowseCatalogAsync's catch list — that would break the
        // never-throws read-path law on a malformed/oversized response.
        var total = mods.TryGetProperty("totalCount", out var tc) && tc.ValueKind == JsonValueKind.Number
            && tc.TryGetInt32(out var totalValue) ? totalValue : 0;

        var categories = new List<CatalogCategory>();
        if (mods.TryGetProperty("facetsData", out var facets) && facets.ValueKind == JsonValueKind.Object
            && facets.TryGetProperty("categoryName", out var cats) && cats.ValueKind == JsonValueKind.Object)
        {
            foreach (var c in cats.EnumerateObject())
                if (c.Value.ValueKind == JsonValueKind.Number && c.Value.TryGetInt32(out var count))
                    categories.Add(new CatalogCategory(c.Name, count));
            categories.Sort((a, b) => b.Count.CompareTo(a.Count));
        }

        var hits = new List<SourceSearchHit>();
        if (mods.TryGetProperty("nodes", out var nodes) && nodes.ValueKind == JsonValueKind.Array)
        {
            foreach (var node in nodes.EnumerateArray())
            {
                if (node.ValueKind != JsonValueKind.Object) continue;
                var modId = Int(node, "modId");
                var name = Str(node, "name");
                if (modId is null || name is null) continue; // per-node guards SKIP, never abort

                string? domain = null;
                if (node.TryGetProperty("game", out var game) && game.ValueKind == JsonValueKind.Object)
                    domain = Str(game, "domainName");
                domain ??= gameDomain;

                string? category = null;
                if (node.TryGetProperty("modCategory", out var mc) && mc.ValueKind == JsonValueKind.Object)
                    category = Str(mc, "name");

                hits.Add(new SourceSearchHit(
                    GameDomain: domain,
                    ModId: modId.Value,
                    Name: name,
                    Author: Str(node, "author"),
                    Summary: Str(node, "summary"),
                    EndorsementCount: Int(node, "endorsements"),
                    Url: $"https://www.nexusmods.com/{domain}/mods/{modId.Value}")
                {
                    // Uid and GameId are what let a card ACT: uid keys the endorse/track mutations, and the
                    // detail query takes a numeric gameId (not a domain slug). The browse document already
                    // requests both — leaving them unmapped makes every card inert, because the detail click
                    // handler bails on a null GameId while the card still looks clickable.
                    Uid = Str(node, "uid"),
                    GameId = Int(node, "gameId"),
                    ThumbnailUrl = Str(node, "thumbnailUrl"),
                    Category = category,
                    Version = Str(node, "version"),
                    DownloadCount = Int(node, "downloads"),
                    UpdatedAt = Date(node, "updatedAt"),
                    ViewerDownloaded = BoolN(node, "viewerDownloaded"),
                    ViewerEndorsed = BoolN(node, "viewerEndorsed"),
                    ViewerUpdateAvailable = BoolN(node, "viewerUpdateAvailable"),
                    ViewerTracked = BoolN(node, "viewerTracked"),
                });
            }
        }

        return new CatalogPage(hits, total, categories);
    }

    /// <summary>
    /// Phase 2 single-mod detail: one GraphQL call built by <see cref="CatalogQueryBuilder.BuildDetail"/>
    /// and mapped by <see cref="MapDetail"/>. Routed through the SAME shared <see cref="SendAsync"/>
    /// transport as every other call on this class — that is what makes the <c>viewer*</c> fields
    /// populate for the signed-in user (mirrors <see cref="BrowseCatalogAsync"/>'s reasoning).
    ///
    /// <para>Read-path law: NEVER throws. Offline / non-2xx / GraphQL <c>errors</c> body / malformed
    /// JSON / <c>{"data":{"mod":null}}</c> (unknown/removed mod) / timeout all degrade to <c>null</c> —
    /// a broken detail fetch must never crash the dialog, only show a failure state.</para>
    /// </summary>
    public async Task<CatalogDetail?> GetModDetailAsync(int gameId, int modId)
    {
        try
        {
            var built = CatalogQueryBuilder.BuildDetail(gameId, modId);
            var body = JsonSerializer.Serialize(new { query = built.Document, variables = built.Variables });

            using var res = await SendAsync(HttpMethod.Post, $"{Base}/v2/graphql", body);
            if (!res.IsSuccessStatusCode) return null;

            using var doc = await ParseAsync(res);
            return MapDetail(doc.RootElement);
        }
        catch (HttpRequestException) { /* offline / DNS / TLS */ }
        catch (JsonException) { /* malformed body */ }
        catch (OperationCanceledException) { /* timeout / cancellation */ }
        return null;
    }

    /// <summary>Test seam for <see cref="MapDetail"/> (the mapper is pure; this keeps the test from
    /// needing HTTP).</summary>
    internal static CatalogDetail? MapDetailForTests(JsonElement root)
        => MapDetail(root);

    /// <summary>
    /// Map a Phase 2 detail response (<c>{ data: { mod: {...} } }</c>) onto a <see cref="CatalogDetail"/>.
    /// Defensive at every level, mirroring <see cref="MapBrowsePage"/>'s shape-guard style: a
    /// missing/renamed/wrong-kind field anywhere yields a null property, and <c>{"data":{"mod":null}}</c>
    /// (unknown/removed mod — a valid, non-error response) yields null overall — NEVER a throw.
    ///
    /// <para><c>DescriptionRaw</c> is passed through completely untouched (BBCode + HTML mixed) — the
    /// plugin never attempts to clean it; that conversion is a Core concern
    /// (<c>ModManager.Core.Nexus.ModDescriptionText</c>).</para>
    ///
    /// <para>Requirements come off <c>modRequirements.nexusRequirements.nodes</c>, which is FLAT (no
    /// nested <c>modRequired</c> object). A requirement can be EXTERNAL: live data returns
    /// <c>modId "0"</c> (a STRING in this position, read via <see cref="StrAny"/> then parsed) with
    /// <c>externalRequirement: true</c> and an off-site <c>url</c> — mapped to <c>ModId = null</c>,
    /// <c>External = true</c>, keeping <c>Url</c>. <c>dlcRequirements</c> is a single object (never a
    /// paged list) and carries no per-mod identity, so it has no corresponding <see cref="CatalogRequirement"/>
    /// row in this contract — it is requested (see <see cref="CatalogQueryBuilder.BuildDetail"/>) but not
    /// mapped, since <see cref="CatalogDetail"/> has no field for it.</para>
    ///
    /// <para><c>Url</c> is built from <c>game.domainName</c> read off the SAME response
    /// (<see cref="CatalogQueryBuilder.BuildDetail"/> requests it) — <see cref="GetModDetailAsync"/>'s
    /// frozen signature carries only a numeric <c>gameId</c>, never a domain slug, so there is no other
    /// source. A missing domain degrades <c>Url</c> to null rather than guessing.</para>
    /// </summary>
    private static CatalogDetail? MapDetail(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
            || !data.TryGetProperty("mod", out var mod) || mod.ValueKind != JsonValueKind.Object)
            return null; // covers missing/malformed shape AND the valid "mod: null" (not found) response

        var modId = Int(mod, "modId");
        var uid = Str(mod, "uid");
        var name = Str(mod, "name");
        if (modId is null || uid is null || name is null) return null; // the contract's non-null fields

        string? category = null;
        if (mod.TryGetProperty("modCategory", out var mc) && mc.ValueKind == JsonValueKind.Object)
            category = Str(mc, "name");

        string? uploader = null;
        if (mod.TryGetProperty("uploader", out var up) && up.ValueKind == JsonValueKind.Object)
            uploader = Str(up, "name");

        string? domain = null;
        if (mod.TryGetProperty("game", out var game) && game.ValueKind == JsonValueKind.Object)
            domain = Str(game, "domainName");

        var requirements = new List<CatalogRequirement>();
        if (mod.TryGetProperty("modRequirements", out var mr) && mr.ValueKind == JsonValueKind.Object
            && mr.TryGetProperty("nexusRequirements", out var nr) && nr.ValueKind == JsonValueKind.Object
            && nr.TryGetProperty("nodes", out var reqNodes) && reqNodes.ValueKind == JsonValueKind.Array)
        {
            foreach (var node in reqNodes.EnumerateArray())
            {
                if (node.ValueKind != JsonValueKind.Object) continue;
                var reqName = Str(node, "modName");
                if (reqName is null) continue; // per-node guard SKIPs, never aborts the whole list

                var external = BoolN(node, "externalRequirement") ?? false;
                // modId arrives as a STRING in this position (live-verified: "0" for external
                // requirements). "0" (or any non-numeric/absent value) maps to ModId = null.
                var reqModIdRaw = StrAny(node, "modId");
                int? reqModId = !external && reqModIdRaw is not null
                    && int.TryParse(reqModIdRaw, out var parsed) && parsed != 0
                    ? parsed
                    : null;

                requirements.Add(new CatalogRequirement(
                    Name: reqName,
                    ModId: reqModId,
                    Url: Str(node, "url"),
                    Notes: Str(node, "notes"),
                    External: external));
            }
        }

        return new CatalogDetail(
            ModId: modId.Value,
            Uid: uid,
            Name: name,
            Author: Str(mod, "author"),
            Uploader: uploader,
            Version: Str(mod, "version"),
            Summary: Str(mod, "summary"),
            DescriptionRaw: Str(mod, "description"),
            ImageUrl: Str(mod, "pictureUrl") ?? Str(mod, "thumbnailLargeUrl"),
            Category: category,
            EndorsementCount: Int(mod, "endorsements"),
            DownloadCount: Int(mod, "downloads"),
            UpdatedAt: Date(mod, "updatedAt"),
            Url: domain is not null ? $"https://www.nexusmods.com/{domain}/mods/{modId.Value}" : null,
            ViewerEndorsed: BoolN(mod, "viewerEndorsed"),
            ViewerTracked: BoolN(mod, "viewerTracked"),
            ViewerDownloaded: BoolN(mod, "viewerDownloaded"),
            Requirements: requirements);
    }

    /// <summary>Parse an ISO-8601 date/time string property; missing, wrong-kind, or unparsable all yield
    /// null rather than throw (no existing date helper in this file to reuse).</summary>
    private static DateTimeOffset? Date(JsonElement obj, string name)
        => Str(obj, name) is { } s && DateTimeOffset.TryParse(s, out var d) ? d : null;

    // --- IModCatalogActions: the four Phase 2 write mutations (endorse/abstain/track/untrack) ---
    //
    // These are the ONLY write paths this catalog surface exposes, and they mutate the signed-in user's
    // real Nexus account (createModEndorsement / abstainFromModEndorsement / trackMod / untrackMod all
    // key off whoever's OAuth bearer rides the request). A caller — the launcher's endorse/track button —
    // must only ever invoke these in direct response to an explicit user click; never from a background
    // sync, a refresh sweep, or (never, ever) a test against the live API.
    //
    // Distinct from IModSource.SetEndorsedAsync(SourceModRef, bool) above (the existing v1 REST
    // endorse/abstain the scan-time flow already uses) — that overload resolves on its SourceModRef
    // parameter and is completely untouched by this addition. This pair is the GraphQL v2 catalog action,
    // keyed by uid (CatalogDetail.Uid / SourceSearchHit.Uid — see the trap note below), reachable only
    // from the in-app mod detail dialog.
    //
    // ⚠ TRAP, live-verified 2026-08-03 (see the plan's "Live-verified GraphQL facts" — do NOT re-derive):
    // endorse/abstain declare `$uid: String!`; track/untrack declare `$uid: ID!`. The pair is NOT
    // symmetric. Getting it backwards is rejected server-side, and because this write path never throws
    // (below), a wrong type surfaces only as "the button silently does nothing" — no exception, no log,
    // just a stuck heart/bookmark. Both mutation consts below are pinned by
    // NexusCatalogActionsTests.CatalogActionsDocumentShapeTests, asserting the type present AND its
    // opposite absent, so a future edit that swaps them fails loudly instead of shipping silent.
    //
    // ⚠ The mod key is `uid`, NOT `modId` — a distinct large numeric string (modId 4733 -> uid
    // "26040386720381", live-verified). It always rides as a JSON variable value; it is never spliced
    // into the document text.

    private const string EndorseMutation =
        "mutation Endorse($uid: String!) { createModEndorsement(modUid: $uid) { success } }";
    private const string AbstainMutation =
        "mutation Abstain($uid: String!) { abstainFromModEndorsement(modUid: $uid) { success } }";
    private const string TrackMutation =
        "mutation Track($uid: ID!) { trackMod(modUid: $uid) { success } }";
    private const string UntrackMutation =
        "mutation Untrack($uid: ID!) { untrackMod(modUid: $uid) { success } }";

    /// <summary>
    /// Endorse (or abstain — un-endorse) a mod by its GraphQL <c>uid</c>, on behalf of the signed-in user.
    /// Routed through the SAME shared <see cref="SendAsync"/> transport as every other call on this
    /// class, so when the host implements <see cref="IAuthorizedSend"/> the OAuth bearer attaches
    /// server-side — that bearer is what makes the mutation land on the caller's own account rather than
    /// failing anonymous (operating law #2: the plugin itself never sees or holds the token).
    ///
    /// <para>Write-path law: NEVER throws. A failing transport, a non-2xx, a GraphQL <c>errors</c> body, a
    /// missing/malformed <c>createModEndorsement</c>/<c>abstainFromModEndorsement</c> payload, or an
    /// explicit <c>success: false</c> all collapse to <c>false</c>. The caller owns the optimistic-UI
    /// revert on <c>false</c> — this method never surfaces a reason, only a bool.</para>
    /// </summary>
    public Task<bool> SetEndorsedAsync(string modUid, bool endorsed)
        => SendActionMutationAsync(
            endorsed ? EndorseMutation : AbstainMutation,
            modUid,
            endorsed ? "createModEndorsement" : "abstainFromModEndorsement");

    /// <summary>
    /// Track (or untrack) a mod by its GraphQL <c>uid</c>, on behalf of the signed-in user. Same
    /// real-account, host-authorized-transport, never-throws contract as
    /// <see cref="SetEndorsedAsync(string, bool)"/> above — see that doc for the full rationale.
    /// </summary>
    public Task<bool> SetTrackedAsync(string modUid, bool tracked)
        => SendActionMutationAsync(
            tracked ? TrackMutation : UntrackMutation,
            modUid,
            tracked ? "trackMod" : "untrackMod");

    /// <summary>
    /// Shared sender for the four action mutations: POSTs <paramref name="document"/> with
    /// <c>{ "uid": modUid }</c> as the sole JSON variable (never spliced into the document text) through
    /// <see cref="SendAsync"/>, then reads <c>data.&lt;payloadField&gt;.success</c>. Write-path law: NEVER
    /// throws — every failure mode (offline transport, non-2xx, GraphQL <c>errors</c> body, malformed
    /// JSON, a missing payload object, or an absent/false <c>success</c>) collapses to <c>false</c>.
    /// </summary>
    private async Task<bool> SendActionMutationAsync(string document, string modUid, string payloadField)
    {
        try
        {
            var body = JsonSerializer.Serialize(new { query = document, variables = new { uid = modUid } });
            using var res = await SendAsync(HttpMethod.Post, $"{Base}/v2/graphql", body);
            if (!res.IsSuccessStatusCode) return false;

            using var doc = await ParseAsync(res);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object
                || !root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object
                || !data.TryGetProperty(payloadField, out var payload) || payload.ValueKind != JsonValueKind.Object)
                return false;

            return BoolN(payload, "success") ?? false;
        }
        catch (HttpRequestException) { /* offline / DNS / TLS */ }
        catch (JsonException) { /* malformed body */ }
        catch (OperationCanceledException) { /* timeout / cancellation */ }
        return false;
    }

    /// <summary>
    /// The rate-limit signal for the bulk read path: an HTTP 429 throws
    /// <see cref="SourceRateLimitException"/> so a sweep stops and reports partial progress (the write
    /// path degrades to a refusal instead — see <see cref="SetEndorsedAsync"/>).
    /// </summary>
    private static void ThrowIfRateLimited(HttpResponseMessage res)
    {
        if ((int)res.StatusCode == TooManyRequests)
            throw new SourceRateLimitException();
    }

    /// <summary>
    /// Map a Nexus refusal code/message to user-facing text (mirrors Core's <c>NexusEndorse</c>). The
    /// two known precondition codes get friendly copy; any other value passes through verbatim so the
    /// API's own human wording surfaces.
    /// </summary>
    private static string FriendlyRefusal(string code) => code switch
    {
        "NOT_DOWNLOADED_MOD" => "You need to download this mod before you can endorse it.",
        "TOO_SOON_AFTER_DOWNLOAD" => "You'll need to wait a little while after downloading before you can endorse this mod.",
        _ => code,
    };

    /// <summary>
    /// Build + send one request. When the host implements <see cref="IAuthorizedSend"/> (0.11.0+), the
    /// plugin builds an UNAUTHENTICATED request and hands it to <c>host.SendAuthorizedAsync</c> — the
    /// host clones it, stamps the OAuth bearer + Nexus-ToS identity headers server-side, and sends. The
    /// plugin never sees a token (operating law #2). Do NOT rely on the returned response's
    /// <c>RequestMessage</c> — the host nulls it.
    ///
    /// <para>Legacy fallback: a pre-OAuth host that isn't <see cref="IAuthorizedSend"/> gets the old
    /// behavior — the Nexus-ToS identity headers plus a per-call <c>host.GetCredential("nexus")</c> read,
    /// attached to this request only and never retained.</para>
    ///
    /// <para>When <paramref name="body"/> is set it rides as <c>application/json</c> content, on either
    /// path.</para>
    /// </summary>
    private async Task<HttpResponseMessage> SendAsync(HttpMethod method, string url, string? body = null)
    {
        var msg = new HttpRequestMessage(method, url);
        msg.Headers.TryAddWithoutValidation("Accept", "application/json");
        if (body is not null)
            msg.Content = new StringContent(body, Encoding.UTF8, "application/json");

        if (_authorized is not null)
            // Host owns auth: it clones the request, stamps the OAuth bearer + Application-Name/Version,
            // and sends. The plugin builds an UNAUTHENTICATED request and never sees a token.
            return await _authorized.SendAuthorizedAsync(msg, "nexus");

        // Legacy fallback: pre-OAuth host that isn't IAuthorizedSend — stamp ToS headers + the api key
        // ourselves, exactly like before this migration.
        msg.Headers.TryAddWithoutValidation("Application-Name", ApplicationName);
        msg.Headers.TryAddWithoutValidation("Application-Version", _appVersion);
#pragma warning disable CS0618 // Documented legacy path for hosts that predate IAuthorizedSend; GetCredential returns null under OAuth hosts.
        var legacyKey = _host.GetCredential("nexus");
#pragma warning restore CS0618
        if (!string.IsNullOrEmpty(legacyKey))
            msg.Headers.TryAddWithoutValidation("apikey", legacyKey);

        return await _http.SendAsync(msg);
    }

    private static async Task<JsonDocument> ParseAsync(HttpResponseMessage res)
    {
        await using var stream = await res.Content.ReadAsStreamAsync();
        return await JsonDocument.ParseAsync(stream);
    }

    // --- tolerant JSON readers (mirror Core's NexusRequests helpers; missing/typed-wrong → null) ---

    private static string? Z(string? s) => string.IsNullOrEmpty(s) ? null : s;

    private static string? Str(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.String ? Z(el.GetString()) : null;

    /// <summary>Like <see cref="Str"/> but also accepts a JSON Number, stringified via
    /// <c>GetRawText()</c> — used ONLY for <c>ModRequirement.modId</c>, which live data shows arriving as
    /// a STRING (GraphQL's <c>ID</c> scalar), but is read defensively in case a differently-typed server
    /// response ever sends it as a number instead. Any other kind (object/array/null/bool) yields null.</summary>
    private static string? StrAny(JsonElement obj, string name)
    {
        if (!obj.TryGetProperty(name, out var el)) return null;
        return el.ValueKind switch
        {
            JsonValueKind.String => Z(el.GetString()),
            JsonValueKind.Number => el.GetRawText(),
            _ => null,
        };
    }

    // TryGet*, not Get*: a Number that doesn't fit the target type (or isn't integral) throws
    // FormatException, and the read paths that call these only catch Http/Json/Cancellation — so an
    // out-of-range count in a malformed response would escape as an unhandled exception. "Typed-wrong
    // -> null" has to mean out-of-range too.
    private static int? Int(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number
           && el.TryGetInt32(out var v) ? v : null;

    private static long? Long(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var el) && el.ValueKind == JsonValueKind.Number
           && el.TryGetInt64(out var v) ? v : null;

    private static bool? BoolN(JsonElement obj, string name)
        => obj.TryGetProperty(name, out var el)
            ? el.ValueKind switch { JsonValueKind.True => true, JsonValueKind.False => false, _ => (bool?)null }
            : null;

    /// <summary>
    /// Best-effort read of a top-level string property from a JSON body. Returns null on any parse
    /// failure or when the property is absent / not a string — a malformed refusal body must never
    /// throw on the write path (mirrors Core's <c>NexusClient.TryReadStringProperty</c>).
    /// </summary>
    private static string? TryReadStringProperty(string json, string name)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.ValueKind == JsonValueKind.Object
                && doc.RootElement.TryGetProperty(name, out var el)
                && el.ValueKind == JsonValueKind.String)
            {
                var s = el.GetString();
                return string.IsNullOrEmpty(s) ? null : s;
            }
        }
        catch (JsonException)
        {
            // Non-JSON body — fall through to null.
        }
        return null;
    }
}
