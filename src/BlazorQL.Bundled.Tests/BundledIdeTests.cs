using System.Collections.Concurrent;

/// <summary>
/// The whole product claim, end to end: one PackageReference and one MapBlazorQL call put a working
/// IDE in front of a real GraphQL endpoint, with nothing deployed alongside the assembly.
/// </summary>
[Category("Browser")]
public class BundledIdeTests :
    BundledFixture
{
    protected override void Configure(BlazorQLIdeOptions options) =>
        options.Endpoint = "/graphql";

    /// <summary>
    /// One assertion covering a lot: a wrong content type, a missing embedded asset, a broken base
    /// href and an integrity failure all surface here, because any of them stops monaco or the
    /// runtime from starting and every one of them logs.
    /// </summary>
    [Test]
    public async Task BootsCleanly()
    {
        var page = await OpenIdeAsync();

        var languages = await page.EvaluateAsync<string[]>(
            "() => monaco.languages.getLanguages().map(_ => _.id)");

        await Assert.That(languages).Contains("graphql").And.Contains("json");
        await Assert.That(ConsoleErrors()).IsEmpty();
    }

    /// <summary>
    /// What the preload links are for: the scripts the runtime starts with are fetched while Monaco
    /// still is, rather than one after another once it is in. Each is asked for once, which takes a
    /// link that says the same of the file as the import that follows does.
    /// </summary>
    [Test]
    public async Task FetchesTheRuntimeWhileMonacoLoads()
    {
        string[] scripts = ["/dotnet.js", "/dotnet.runtime.", "/dotnet.native.", "/BlazorBoot."];
        var page = await NewPageAsync();
        var asked = new ConcurrentQueue<string>();
        page.Request += (_, request) =>
        {
            if (request.Url.EndsWith(".js", StringComparison.Ordinal))
            {
                asked.Enqueue(request.Url);
            }
        };
        var monaco = new TaskCompletionSource();
        await page.RouteAsync(
            "**/vs/editor/editor.main.js",
            async route =>
            {
                await monaco.Task;
                await route.ContinueAsync();
            });

        await page.GotoAsync(IdeUrl + "/", waitUntil: WaitUntilState.Commit);
        await page.WaitForFunctionAsync(
            """
            scripts => {
                const fetched = performance.getEntriesByType('resource').map(_ => _.name);
                return scripts.every(script => fetched.some(_ => _.includes(script)));
            }
            """,
            scripts,
            timeout: 30_000);

        monaco.SetResult();
        await page.WaitForSelectorAsync("[data-testid='blazorql'][data-ready]", timeout: 90_000);

        foreach (var script in scripts)
        {
            await Assert.That(asked.Count(_ => _.Contains(script, StringComparison.Ordinal))).IsEqualTo(1).Because(script);
        }

        await Assert.That(ConsoleErrors()).IsEmpty();
    }

    /// <summary>
    /// A start that fails links to a new issue on BlazorQL's own repository, since the whole page is
    /// BlazorQL's. The server it is mounted in is not, so the issue does not name it.
    /// </summary>
    [Test]
    public async Task AFailedStartLinksToAnIssue()
    {
        var page = await NewPageAsync();
        await page.RouteAsync("**/_framework/blazor.webassembly*.js", _ => _.AbortAsync());
        await page.GotoAsync(IdeUrl + "/");

        var link = await page.WaitForSelectorAsync(".blazor-boot-report", timeout: 30_000);
        var address = await link!.GetAttributeAsync("href");
        await Assert.That(address).StartsWith("https://github.com/SimonCropp/BlazorQL/issues/new?title=BlazorQL+could+not+start");
        await Assert.That(address).DoesNotContain(new Uri(BaseUrl).Host);
    }

    /// <summary>
    /// Browser to http to the host app's own schema and back — the loop the WebAssembly sample
    /// cannot exercise, because its schema runs in the browser.
    /// </summary>
    [Test]
    public async Task RunsAQueryAgainstTheServer()
    {
        var page = await OpenIdeAsync();

        await page.EvaluateAsync(
            """
            () => {
                const editor = monaco.editor.getEditors()[0];
                editor.setValue('{ id isTest }');
            }
            """);
        await page.ClickAsync("[data-testid='execute']");

        await page.WaitForFunctionAsync(
            """
            () => monaco.editor
                    .getModels()
                    .some(_ => _.uri.path.includes('response') &&
                               _.getValue().includes('abc123'))
            """,
            timeout: 30_000);

        await Assert.That(ConsoleErrors()).IsEmpty();
    }

    /// <summary>Introspection reached the server and the doc explorer rendered what came back.</summary>
    [Test]
    public async Task IntrospectsTheServerSchema()
    {
        var page = await OpenIdeAsync();

        await page.ClickAsync("[data-testid='sidebar-docs']");
        await page.WaitForSelectorAsync("[data-testid='doc-root']", timeout: 30_000);

        // A type only the server could have told us about.
        await page.WaitForSelectorAsync(
            "[data-testid='plugin-pane']:has-text('TestEnum')",
            timeout: 30_000);

        await Assert.That(ConsoleErrors()).IsEmpty();
    }

    /// <summary>Schema-aware completion, which only works if introspection actually round-tripped.</summary>
    [Test]
    public async Task CompletionOffersServerSchemaFields()
    {
        var page = await OpenIdeAsync();

        await page.EvaluateAsync(
            """
            () => {
                const editor = monaco.editor.getEditors()[0];
                editor.setValue('{ ');
                const model = editor.getModel();
                const line = model.getLineCount();
                editor.setPosition({ lineNumber: line, column: model.getLineMaxColumn(line) });
                editor.focus();
                editor.trigger('test', 'editor.action.triggerSuggest', {});
            }
            """);

        await page.WaitForSelectorAsync(".suggest-widget .monaco-list-row", timeout: 60_000);
        var suggestions = await page.EvaluateAsync<string[]>(
            """
            () => Array.from(document.querySelectorAll('.suggest-widget .monaco-list-row'))
                    .map(_ => _.querySelector('.label-name'))
                    .filter(_ => _)
                    .map(_ => _.textContent.trim())
            """);

        await Assert.That(suggestions).Contains("test").And.Contains("person");
    }

    /// <summary>
    /// The whole chain the derived namespace travels: the mount, into the page's config block,
    /// through the host shell to the component, and out to the keys the browser actually writes.
    /// </summary>
    /// <remarks>
    /// The bare <c>blazorql:</c> assertion is the regression: localStorage is scoped to an origin
    /// and not to a path, so while every IDE took that prefix, a mount here opened the tabs of any
    /// other IDE that had been served on the same host and port — a Blazor app's own explorer page
    /// during development being the way it usually shows up.
    /// </remarks>
    [Test]
    public async Task StorageKeysCarryTheAppAndMountNamespace()
    {
        var page = await OpenIdeAsync();
        var key = $"blazorql/{ApplicationName}/blazorql:tabState";

        await page.EvaluateAsync(
            "() => monaco.editor.getEditors()[0].setValue('{ id } # marker-b7f2')");

        // Writes are debounced, so the key arrives a moment after the edit.
        await page.WaitForFunctionAsync(
            "key => (localStorage.getItem(key) ?? '').includes('marker-b7f2')",
            key,
            timeout: 30_000);

        var strayKeys = await page.EvaluateAsync<string[]>(
            "() => Object.keys(localStorage).filter(_ => _.startsWith('blazorql:'))");

        await Assert.That(strayKeys).IsEmpty();
        await Assert.That(ConsoleErrors()).IsEmpty();
    }
}
/// <summary>
/// The IDE behind a reverse proxy that mounts the whole app under a prefix. Everything hinges on
/// the base href the middleware writes into index.html.
/// </summary>
[Category("Browser")]
public class SubPathBundledIdeTests :
    BundledFixture
{
    protected override string PathBase => "/app";

    protected override void Configure(BlazorQLIdeOptions options) =>
        options.Endpoint = "/graphql";

    /// <summary>
    /// UsePathBase answers a request without the prefix too, so the schema is gated to requests that
    /// came through it — the way an IIS virtual directory only ever sees its own.
    /// </summary>
    protected override void MapSchema(WebApplication app)
    {
        app.Use((context, next) =>
        {
            if (context.Request.PathBase.HasValue)
            {
                return next();
            }

            context.Response.StatusCode = StatusCodes.Status404NotFound;
            return Task.CompletedTask;
        });
        base.MapSchema(app);
    }

    [Test]
    public async Task BootsUnderAPathBase()
    {
        var page = await OpenIdeAsync();

        await Assert.That(page.Url).Contains("/app/blazorql/");
        await Assert.That(ConsoleErrors()).IsEmpty();
    }

    /// <summary>"/graphql" is the app's route, so the IDE posts to /app/graphql and not the origin's.</summary>
    [Test]
    public async Task IntrospectsTheSchemaUnderThePathBase()
    {
        var page = await OpenIdeAsync();

        await page.ClickAsync("[data-testid='sidebar-docs']");
        await page.WaitForSelectorAsync(
            "[data-testid='plugin-pane']:has-text('TestEnum')",
            timeout: 30_000);

        await Assert.That(ConsoleErrors()).IsEmpty();
    }
}
/// <summary>
/// The IDE mapped inside a route group, the ordinary way to put it behind a policy. A group adds
/// to the routes and leaves PathBase alone, so a base href built from the mount pattern alone
/// points every asset outside the group.
/// </summary>
[Category("Browser")]
public class RouteGroupBundledIdeTests :
    BundledFixture
{
    protected override string Group => "/admin";

    protected override void Configure(BlazorQLIdeOptions options) =>
        options.Endpoint = "/graphql";

    [Test]
    public async Task BootsInsideARouteGroup()
    {
        var page = await OpenIdeAsync();

        await Assert.That(page.Url).Contains("/admin/blazorql/");
        await Assert.That(ConsoleErrors()).IsEmpty();
    }
}
/// <summary>The degenerate mount, which breaks naive prefix arithmetic.</summary>
[Category("Browser")]
public class RootMountBundledIdeTests :
    BundledFixture
{
    protected override string Mount => "/";

    protected override void Configure(BlazorQLIdeOptions options) =>
        options.Endpoint = "/graphql";

    [Test]
    public async Task BootsAtTheRoot()
    {
        await OpenIdeAsync();
        await Assert.That(ConsoleErrors()).IsEmpty();
    }
}
/// <summary>
/// A consumer with UseResponseCompression turned on globally. Double-encoding is not subtle - the
/// runtime fails to boot - so a browser test is the strongest available form of this assertion.
/// </summary>
[Category("Browser")]
public class CompressedBundledIdeTests :
    BundledFixture
{
    protected override bool UseResponseCompression => true;

    protected override void Configure(BlazorQLIdeOptions options) =>
        options.Endpoint = "/graphql";

    [Test]
    public async Task SurvivesTheHostsOwnResponseCompression()
    {
        await OpenIdeAsync();
        await Assert.That(ConsoleErrors()).IsEmpty();
    }
}
/// <summary>
/// A mount with a separate subscription endpoint, which is what a real server usually looks like:
/// queries over http, subscriptions over a websocket. The IDE's fetcher is then a SplitFetcher, and
/// the status footer has to see through it to the transport a query actually went out on.
/// </summary>
[Category("Browser")]
public class SplitEndpointTests :
    BundledFixture
{
    protected override void Configure(BlazorQLIdeOptions options)
    {
        options.Endpoint = "/graphql";
        // Nothing listens on it; this suite runs no subscription. Setting it is what makes the
        // fetcher a split one.
        options.SubscriptionEndpoint = "ws://127.0.0.1:1/graphql";
    }

    [Test]
    public async Task TheFooterReportsTheHttpStatusOfAQuery()
    {
        var page = await OpenIdeAsync();

        await page.EvaluateAsync(
            "() => monaco.editor.getEditors()[0].setValue('{ id isTest }')");
        await page.ClickAsync("[data-testid='execute']");

        await page.WaitForFunctionAsync(
            """
            () => monaco.editor
                    .getModels()
                    .some(_ => _.uri.path.includes('response') &&
                               _.getValue().includes('abc123'))
            """,
            timeout: 30_000);

        var status = await page.WaitForSelectorAsync("[data-testid='status-line']", timeout: 10_000);

        await Assert.That(await status!.TextContentAsync()).StartsWith("200 ·").And.EndsWith("ms");
        await Assert.That(ConsoleErrors()).IsEmpty();
    }
}
