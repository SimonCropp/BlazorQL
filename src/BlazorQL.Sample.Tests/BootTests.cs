using System.Collections.Concurrent;

/// <summary>
/// The foundation smoke: the published sample boots with the BlazorMonaco editor stack — Monaco
/// mounted, graphql/json languages present, and, decisively, a console free of errors, which is
/// where asset and MIME failures land while the page otherwise looks fine.
/// </summary>
[Category("Browser")]
public class BootTests :
    BrowserFixture
{
    [Test]
    public async Task BootsCleanly()
    {
        var page = await NewPageAsync();
        await page.GoToAppAsync(BaseUrl);

        var languages = await page.EvaluateAsync<string[]>(
            """
            () => monaco.languages
                    .getLanguages()
                    .map(_ => _.id)
                    .filter(_ => ['graphql', 'json'].includes(_))
            """);
        await Assert.That(languages).IsEquivalentTo(["graphql", "json"]);

        await Assert.That(ConsoleErrors()).IsEmpty();
    }

    [Test]
    public async Task HomeBootsCleanly()
    {
        var page = await NewPageAsync();
        await page.GoToHomeAsync(BaseUrl);

        await Assert.That(ConsoleErrors()).IsEmpty();
    }

    /// <summary>
    /// An address the router cannot match renders the sample's not-found page — the host serves
    /// the app for any extensionless path, so the 404 is the router's to answer.
    /// </summary>
    [Test]
    public async Task AnUnknownRouteRendersTheNotFoundPage()
    {
        var page = await NewPageAsync();
        await page.GotoAsync($"{BaseUrl}/nothing-here");

        await page.WaitForSelectorAsync(".route-missing", 90);

        await Assert.That(ConsoleErrors()).IsEmpty();
    }

    /// <summary>
    /// A start that fails links to a new issue on the repository the page names on the boot script's
    /// tag, and the issue does not say where the app is hosted.
    /// </summary>
    [Test]
    public async Task AFailedStartLinksToAnIssue()
    {
        var page = await NewPageAsync();
        await page.RouteAsync("**/_framework/blazor.webassembly*.js", _ => _.AbortAsync());
        await page.GotoAsync($"{BaseUrl}/");

        var link = await page.WaitForSelectorAsync(".blazor-boot-report", 30);
        var address = await link!.GetAttributeAsync("href");
        await Assert.That(address).StartsWith("https://github.com/SimonCropp/BlazorQL/issues/new?title=BlazorQL+could+not+start");
        await Assert.That(address).DoesNotContain(new Uri(BaseUrl).Host);
    }

    /// <summary>
    /// The boot script ships in the package, so a page that names no repository, a consuming app's
    /// say, gets no link: its failures must not land on BlazorQL's issues.
    /// </summary>
    [Test]
    public async Task AFailedStartHasNoLinkWithoutARepository()
    {
        var page = await NewPageAsync();
        await page.AddInitScriptAsync(
            """
            new MutationObserver(() =>
                document.querySelector('script[data-github-repo]')?.removeAttribute('data-github-repo'))
                .observe(document, { childList: true, subtree: true });
            """);
        await page.RouteAsync("**/_framework/blazor.webassembly*.js", _ => _.AbortAsync());
        await page.GotoAsync($"{BaseUrl}/");

        await page.WaitForSelectorAsync(".blazor-boot-failed", 30);
        await Assert.That(await page.Locator("script[data-github-repo]").CountAsync()).IsEqualTo(0);
        await Assert.That(await page.Locator(".blazor-boot-report").CountAsync()).IsEqualTo(0);
    }
}
/// <summary>
/// The same smoke with the app mounted under a sub-path — how GitHub Pages hosts it. Every asset
/// reference resolves through the base href, and this is the fixture that keeps it that way.
/// </summary>
[Category("Browser")]
public class SubpathBootTests :
    BrowserFixture
{
    protected override string PathBase => "/BlazorQL";

    [Test]
    public async Task BootsCleanlyUnderTheSubpath()
    {
        var page = await NewPageAsync();
        await page.GoToAppAsync(BaseUrl);

        var languages = await page.EvaluateAsync<string[]>(
            """
            () => monaco.languages
                    .getLanguages()
                    .map(_ => _.id)
                    .filter(_ => ['graphql', 'json'].includes(_))
            """);
        await Assert.That(languages).IsEquivalentTo(["graphql", "json"]);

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

        await page.GotoAsync($"{BaseUrl}/explorer", waitUntil: WaitUntilState.Commit);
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
        await page.WaitForIdeReadyAsync();

        foreach (var script in scripts)
        {
            await Assert.That(asked.Count(_ => _.Contains(script, StringComparison.Ordinal))).IsEqualTo(1).Because(script);
        }

        await Assert.That(ConsoleErrors()).IsEmpty();
    }

    /// <summary>
    /// The home page's explorer link and the sidecar's IDE deep link are relative hrefs; this is
    /// what keeps them resolving through the base href rather than to the site root.
    /// </summary>
    [Test]
    public async Task HomeLinksResolveUnderTheSubpath()
    {
        var page = await NewPageAsync();
        await page.GoToHomeAsync(BaseUrl);

        await page.ClickAsync("[data-testid='open-explorer']");
        await page.WaitForIdeReadyAsync();
        await Assert.That(page.Url).Contains("/BlazorQL/explorer");

        await Assert.That(ConsoleErrors()).IsEmpty();
    }
}
