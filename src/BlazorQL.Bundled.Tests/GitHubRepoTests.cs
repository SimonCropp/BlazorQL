/// <summary>
/// <see cref="BlazorQLIdeOptions.GitHubRepo"/>: the link a failed start has to report it with, which
/// is there only when the app asks for one. The start is failed by a stand-in for Blazor's own script,
/// so the page, blazorql-boot.js and BlazorBoot are the real ones.
/// </summary>
[Category("Browser")]
public class GitHubRepoTests :
    BundledFixture
{
    protected override void Configure(BlazorQLIdeOptions options)
    {
        options.GitHubRepo = "owner/orders";
        // The link has to work under the policy the package writes.
        options.WriteContentSecurityPolicy = true;
    }

    [Test]
    public async Task AFailedStartLinksToANewIssue()
    {
        var page = await NewPageAsync();
        await page.OpenFailedStartAsync(IdeUrl);

        var link = await page.Locator(".blazor-boot-report").GetAttributeAsync("href");

        await Assert.That(link).StartsWith("https://github.com/owner/orders/issues/new?");
        await Assert.That(WebUtility.UrlDecode(link)).Contains("BlazorQL could not start: Broke while starting.");
    }
}

/// <summary>Without the option, a failed start says why and links nowhere.</summary>
[Category("Browser")]
public class WithoutGitHubRepoTests :
    BundledFixture
{
    [Test]
    public async Task AFailedStartHasNoLink()
    {
        var page = await NewPageAsync();
        await page.OpenFailedStartAsync(IdeUrl);

        await Assert.That(await page.Locator(".blazor-boot-report").CountAsync()).IsEqualTo(0);
    }

    [Test]
    public async Task ThePageNamesNoRepository()
    {
        using var client = new HttpClient();

        var html = await client.GetStringAsync(IdeUrl + "/");

        await Assert.That(html).DoesNotContain("data-github-repo");
    }
}

/// <summary>
/// The value is encoded into the attribute, so nothing in it can end the tag, and it shares the tag
/// with a nonce. Rendered without mounting, as mounting refuses a value like this one.
/// </summary>
public class EncodedGitHubRepoTests
{
    [Test]
    public async Task TheValueCannotBreakOutOfItsAttribute()
    {
        var options = new BlazorQLIdeOptions
        {
            GitHubRepo = "owner/\"><script>alert(1)</script>",
            Nonce = _ => "abc123"
        };
        var endpoint = new IdeEndpoint(options, "/blazorql", "Orders");
        var body = new MemoryStream();
        var context = new DefaultHttpContext();
        context.Response.Body = body;

        await endpoint.WriteIndex(context);

        var html = Encoding.UTF8.GetString(body.ToArray());
        await Assert.That(html).DoesNotContain("<script>alert(1)");
        await Assert.That(html).Contains(
            """<script nonce="abc123" src="_content/BlazorQL/blazorql-boot.js" data-github-repo="owner/&quot;&gt;&lt;script&gt;alert(1)&lt;/script&gt;"></script>""");
    }
}

/// <summary>A mistyped repository stops the app from starting, rather than waiting for a failed start.</summary>
public class GitHubRepoValidationTests
{
    static void Map(string? repo)
    {
        var app = WebApplication.CreateBuilder().Build();
        app.MapBlazorQL(_ => _.GitHubRepo = repo);
    }

    [Test]
    [Arguments(null)]
    [Arguments("")]
    [Arguments(" ")]
    [Arguments("owner/orders")]
    [Arguments("owner/orders.api")]
    [Arguments("https://github.com/owner/orders")]
    [Arguments("https://github.com/owner/orders.git")]
    [Arguments("https://github.example.com/owner/orders/")]
    [Arguments("http://github.example.com:8080/owner/orders")]
    public async Task ARepositoryIsAccepted(string? repo) =>
        await Assert.That(() => Map(repo)).ThrowsNothing();

    [Test]
    [Arguments("orders")]
    [Arguments("/owner/orders")]
    [Arguments("owner/orders/issues")]
    [Arguments("owner/orders\n")]
    [Arguments("github.com/orders")]
    [Arguments("github.com/owner/orders")]
    [Arguments("git@github.com:owner/orders.git")]
    [Arguments("ssh://git@github.com/owner/orders")]
    [Arguments("https://github.com/owner")]
    [Arguments("https://github.com/owner/orders/issues")]
    [Arguments("https://user:secret@github.com/owner/orders")]
    public async Task AnythingElseIsRefused(string repo)
    {
        var exception = await Assert.That(() => Map(repo)).Throws<ArgumentException>();

        await Assert.That(exception!.Message).Contains("BlazorQLIdeOptions.GitHubRepo");
        await Assert.That(exception.Message).DoesNotContain("secret");
    }
}

/// <summary>
/// Monaco's loader not arriving leaves the page without the require blazorql-boot.js waits on, and the
/// app starts all the same, so whatever is wrong is shown rather than a spinner that never ends.
/// </summary>
[Category("Browser")]
public class MissingMonacoLoaderTests :
    BundledFixture
{
    protected override void Configure(BlazorQLIdeOptions options) =>
        options.GitHubRepo = "owner/orders";

    [Test]
    public async Task TheAppStillStarts()
    {
        var page = await NewPageAsync();
        await page.RouteAsync("**/vs/loader.js", _ => _.AbortAsync());

        await page.GotoAsync(IdeUrl + "/");

        // The app rendering is what takes the loading screen off the page.
        await Assertions.Expect(page.Locator(".blazor-boot")).ToHaveCountAsync(0, timeout: 60_000);
    }

    [Test]
    public async Task AFailedStartStillLinksToANewIssue()
    {
        var page = await NewPageAsync();
        await page.RouteAsync("**/vs/loader.js", _ => _.AbortAsync());
        await page.OpenFailedStartAsync(IdeUrl);

        var link = await page.Locator(".blazor-boot-report").GetAttributeAsync("href");

        await Assert.That(link).StartsWith("https://github.com/owner/orders/issues/new?");
    }
}

static class FailedStart
{
    /// <summary>
    /// Opens the IDE with a stand-in for blazor.webassembly.js whose start throws, and waits for the
    /// loading screen to say so and for the link, if there is to be one, to have been added with it.
    /// </summary>
    public static async Task OpenFailedStartAsync(this IPage page, string ideUrl)
    {
        await page.RouteAsync(
            "**/_framework/blazor.webassembly.js",
            _ => _.FulfillAsync(
                contentType: "text/javascript",
                body: "window.Blazor = { start() { throw new Error('Broke while starting.'); } };"));
        await page.GotoAsync(ideUrl + "/");
        await page.WaitForSelectorAsync(".blazor-boot-failed", timeout: 60_000);
        await Assertions.Expect(page.Locator(".blazor-boot-error")).ToHaveTextAsync("Broke while starting.");
    }
}
