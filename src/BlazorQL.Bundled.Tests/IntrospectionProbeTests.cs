using System.Collections.Concurrent;

/// <summary>
/// An endpoint that has not implemented the spec drafts' introspection additions — GraphQL.NET by
/// default — rejects any document asking for one, whole, leaving an error in the server's logs.
/// The IDE probes the introspection types first and asks only for what the server has, so no
/// introspection it sends is ever rejected.
/// </summary>
[Category("Browser")]
public class IntrospectionProbeTests :
    BundledFixture
{
    // Static: the host is built once per class, by whichever instance runs first.
    static readonly ConcurrentQueue<string> rejected = new();

    protected override void Configure(BlazorQLIdeOptions options) =>
        options.Endpoint = "/graphql";

    /// <summary>
    /// Answers any document asking for isRepeatable the way GraphQL.NET does when the feature is
    /// off, and notes it: the sample schema has no repeatable directives either way.
    /// </summary>
    protected override void MapSchema(WebApplication app)
    {
        app.Use(async (context, next) =>
        {
            if (context.Request.Path == "/graphql" &&
                HttpMethods.IsPost(context.Request.Method))
            {
                context.Request.EnableBuffering();
                using var reader = new StreamReader(context.Request.Body, leaveOpen: true);
                var body = await reader.ReadToEndAsync();
                context.Request.Body.Position = 0;
                if (body.Contains("isRepeatable", StringComparison.Ordinal))
                {
                    rejected.Enqueue(body);
                    context.Response.ContentType = "application/json";
                    await context.Response.WriteAsync(
                        """{"errors":[{"message":"Cannot query field 'isRepeatable' on type '__Directive'."}]}""");
                    return;
                }
            }

            await next();
        });
        app.MapSampleSchema();
    }

    [Test]
    public async Task NoIntrospectionIsRejected()
    {
        var page = await NewPageAsync();
        var introspections = new ConcurrentQueue<string>();
        page.Request += (_, request) =>
        {
            if (request is {Method: "POST", PostData: { } data} &&
                data.Contains("query Introspection", StringComparison.Ordinal))
            {
                introspections.Enqueue(
                    data.Contains("query IntrospectionSupport", StringComparison.Ordinal) ? "probe" :
                    // The schema description is the addition GraphQL.NET always lists, so asking for
                    // it shows the probe chose the query rather than the portable one being sent.
                    data.Contains("__schema {\\n    description", StringComparison.Ordinal) ? "probed schema" :
                    "portable schema");
            }
        };

        await page.GotoAsync(IdeUrl + "/");
        await page.WaitForSelectorAsync("[data-testid='blazorql'][data-ready]", timeout: 90_000);

        await Assert.That(string.Join(",", introspections)).IsEqualTo("probe,probed schema");
        await Assert.That(rejected).IsEmpty();

        await page.ClickAsync("[data-testid='sidebar-docs']");
        await page.WaitForSelectorAsync(
            "[data-testid='plugin-pane']:has-text('TestEnum')",
            timeout: 30_000);
    }
}
