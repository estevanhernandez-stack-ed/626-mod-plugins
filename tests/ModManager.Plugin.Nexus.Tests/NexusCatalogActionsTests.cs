using System.Net;
using ModManager.Plugins.Abstractions;

namespace ModManager.Plugin.Nexus.Tests;

// Phase 2 write-path tests for IModCatalogActions (endorse/track from the in-app detail dialog). These
// are the ONLY tests in the plugin suite that touch a mutation — and they NEVER touch the live API: every
// call here goes through CaptureHost / StubHandler / FailingHost, the same stub-transport fixtures Task 3's
// detail tests use. Mutating the maintainer's real Nexus account from a test run is the one failure mode
// this file exists to make impossible.
//
// The trap this file exists to pin: endorse/abstain declare `$uid: String!`; track/untrack declare
// `$uid: ID!`. Live-verified 2026-08-03 (see the plan's "Live-verified GraphQL facts") — the pair is NOT
// symmetric, and getting it backwards is rejected server-side but swallowed by the never-throws law, so a
// wrong type would surface only as "the button silently does nothing." Every document-shape test below
// asserts the declared type explicitly, both the one that must be present and the one that must NOT be.

// --- document shape: exact mutation text + the uid riding as a JSON variable (never spliced in) ---
public class CatalogActionsDocumentShapeTests
{
    private const string Uid = "26040386720381";

    [Fact]
    public async Task Endorse_posts_the_exact_document_with_String_uid_variable()
    {
        var host = new CaptureHost();
        var src = new NexusModSource(host);

        _ = await ((IModCatalogActions)src).SetEndorsedAsync(Uid, endorsed: true);

        Assert.NotNull(host.LastBody);
        Assert.Contains(
            "mutation Endorse($uid: String!) { createModEndorsement(modUid: $uid) { success } }",
            host.LastBody);
        Assert.DoesNotContain("$uid: ID!", host.LastBody);
        Assert.Contains($"\"uid\":\"{Uid}\"", host.LastBody); // the uid rides as a variable value...
        Assert.DoesNotContain($"modUid: {Uid}", host.LastBody); // ...never spliced into the document text
    }

    [Fact]
    public async Task Abstain_posts_the_exact_document_with_String_uid_variable()
    {
        var host = new CaptureHost();
        var src = new NexusModSource(host);

        _ = await ((IModCatalogActions)src).SetEndorsedAsync(Uid, endorsed: false);

        Assert.NotNull(host.LastBody);
        Assert.Contains(
            "mutation Abstain($uid: String!) { abstainFromModEndorsement(modUid: $uid) { success } }",
            host.LastBody);
        Assert.DoesNotContain("$uid: ID!", host.LastBody);
        Assert.Contains($"\"uid\":\"{Uid}\"", host.LastBody);
    }

    [Fact]
    public async Task Track_posts_the_exact_document_with_ID_uid_variable()
    {
        var host = new CaptureHost();
        var src = new NexusModSource(host);

        _ = await ((IModCatalogActions)src).SetTrackedAsync(Uid, tracked: true);

        Assert.NotNull(host.LastBody);
        Assert.Contains(
            "mutation Track($uid: ID!) { trackMod(modUid: $uid) { success } }",
            host.LastBody);
        Assert.DoesNotContain("$uid: String!", host.LastBody);
        Assert.Contains($"\"uid\":\"{Uid}\"", host.LastBody);
    }

    [Fact]
    public async Task Untrack_posts_the_exact_document_with_ID_uid_variable()
    {
        var host = new CaptureHost();
        var src = new NexusModSource(host);

        _ = await ((IModCatalogActions)src).SetTrackedAsync(Uid, tracked: false);

        Assert.NotNull(host.LastBody);
        Assert.Contains(
            "mutation Untrack($uid: ID!) { untrackMod(modUid: $uid) { success } }",
            host.LastBody);
        Assert.DoesNotContain("$uid: String!", host.LastBody);
        Assert.Contains($"\"uid\":\"{Uid}\"", host.LastBody);
    }
}

// --- SetEndorsedAsync behavior: success/failure/error/offline, all resolving to a bool, never a throw ---
public class CatalogActionsSetEndorsedBehaviorTests
{
    private const string Uid = "26040386720381";

    [Fact]
    public async Task Endorse_success_true_yields_true()
    {
        var h = new StubHandler(HttpStatusCode.OK, """{ "data": { "createModEndorsement": { "success": true } } }""");
        var result = await ((IModCatalogActions)h.Source()).SetEndorsedAsync(Uid, endorsed: true);
        Assert.True(result);
    }

    [Fact]
    public async Task Endorse_success_false_yields_false()
    {
        var h = new StubHandler(HttpStatusCode.OK, """{ "data": { "createModEndorsement": { "success": false } } }""");
        var result = await ((IModCatalogActions)h.Source()).SetEndorsedAsync(Uid, endorsed: true);
        Assert.False(result);
    }

    [Fact]
    public async Task Abstain_success_true_yields_true()
    {
        var h = new StubHandler(HttpStatusCode.OK, """{ "data": { "abstainFromModEndorsement": { "success": true } } }""");
        var result = await ((IModCatalogActions)h.Source()).SetEndorsedAsync(Uid, endorsed: false);
        Assert.True(result);
    }

    [Fact]
    public async Task GraphQL_errors_body_yields_false_without_throwing()
    {
        var h = new StubHandler(HttpStatusCode.OK, """{ "errors": [ { "message": "nope" } ] }""");
        var result = await ((IModCatalogActions)h.Source()).SetEndorsedAsync(Uid, endorsed: true);
        Assert.False(result);
    }

    [Fact]
    public async Task Non_2xx_yields_false_without_throwing()
    {
        var h = new StubHandler(HttpStatusCode.InternalServerError, "{}");
        var result = await ((IModCatalogActions)h.Source()).SetEndorsedAsync(Uid, endorsed: true);
        Assert.False(result);
    }

    [Fact]
    public async Task Malformed_json_yields_false_without_throwing()
    {
        var h = new StubHandler(HttpStatusCode.OK, "not json");
        var result = await ((IModCatalogActions)h.Source()).SetEndorsedAsync(Uid, endorsed: true);
        Assert.False(result);
    }

    [Fact]
    public async Task Missing_payload_field_yields_false_without_throwing()
    {
        var h = new StubHandler(HttpStatusCode.OK, """{ "data": { } }""");
        var result = await ((IModCatalogActions)h.Source()).SetEndorsedAsync(Uid, endorsed: true);
        Assert.False(result);
    }

    [Fact]
    public async Task A_throwing_transport_yields_false_with_nothing_escaping()
    {
        var result = await ((IModCatalogActions)new NexusModSource(new FailingHost())).SetEndorsedAsync(Uid, endorsed: true);
        Assert.False(result);
    }
}

// --- SetTrackedAsync behavior: same matrix as endorse, over the track/untrack pair ---
public class CatalogActionsSetTrackedBehaviorTests
{
    private const string Uid = "26040386720381";

    [Fact]
    public async Task Track_success_true_yields_true()
    {
        var h = new StubHandler(HttpStatusCode.OK, """{ "data": { "trackMod": { "success": true } } }""");
        var result = await ((IModCatalogActions)h.Source()).SetTrackedAsync(Uid, tracked: true);
        Assert.True(result);
    }

    [Fact]
    public async Task Track_success_false_yields_false()
    {
        var h = new StubHandler(HttpStatusCode.OK, """{ "data": { "trackMod": { "success": false } } }""");
        var result = await ((IModCatalogActions)h.Source()).SetTrackedAsync(Uid, tracked: true);
        Assert.False(result);
    }

    [Fact]
    public async Task Untrack_success_true_yields_true()
    {
        var h = new StubHandler(HttpStatusCode.OK, """{ "data": { "untrackMod": { "success": true } } }""");
        var result = await ((IModCatalogActions)h.Source()).SetTrackedAsync(Uid, tracked: false);
        Assert.True(result);
    }

    [Fact]
    public async Task GraphQL_errors_body_yields_false_without_throwing()
    {
        var h = new StubHandler(HttpStatusCode.OK, """{ "errors": [ { "message": "nope" } ] }""");
        var result = await ((IModCatalogActions)h.Source()).SetTrackedAsync(Uid, tracked: true);
        Assert.False(result);
    }

    [Fact]
    public async Task Non_2xx_yields_false_without_throwing()
    {
        var h = new StubHandler(HttpStatusCode.InternalServerError, "{}");
        var result = await ((IModCatalogActions)h.Source()).SetTrackedAsync(Uid, tracked: true);
        Assert.False(result);
    }

    [Fact]
    public async Task Malformed_json_yields_false_without_throwing()
    {
        var h = new StubHandler(HttpStatusCode.OK, "not json");
        var result = await ((IModCatalogActions)h.Source()).SetTrackedAsync(Uid, tracked: true);
        Assert.False(result);
    }

    [Fact]
    public async Task A_throwing_transport_yields_false_with_nothing_escaping()
    {
        var result = await ((IModCatalogActions)new NexusModSource(new FailingHost())).SetTrackedAsync(Uid, tracked: true);
        Assert.False(result);
    }
}
