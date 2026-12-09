using System.Collections.Concurrent;

/// <summary>
/// The probe decides what the schema query asks for, so the load has to survive the probe being
/// wrong or refused. Both cases run the IDE's own schema load against a stock GraphQL.NET schema,
/// which rejects specifiedByURL and isRepeatable, through a fetcher that misbehaves on the probe.
/// </summary>
/// <remarks>Rendered as <see cref="IdeDisposeTests"/> is: the load under test is the one a swapped fetcher starts.</remarks>
public class IntrospectionFallbackTests
{
    /// <summary>What a server implementing every draft addition lists for the probe.</summary>
    internal const string FullListing =
        """
        {
          "data": {
            "schema": { "fields": [ { "name": "description" }, { "name": "types" } ] },
            "type": { "fields": [
              { "name": "specifiedByURL", "args": [] },
              { "name": "inputFields", "args": [ { "name": "includeDeprecated" } ] }
            ] },
            "field": { "fields": [ { "name": "args", "args": [ { "name": "includeDeprecated" } ] } ] },
            "directive": { "fields": [
              { "name": "isRepeatable", "args": [] },
              { "name": "args", "args": [ { "name": "includeDeprecated" } ] }
            ] },
            "inputValue": { "fields": [ { "name": "isDeprecated" }, { "name": "deprecationReason" } ] }
          }
        }
        """;

    static readonly ISchema schema = Schema.For("type Query { value(current: Int): String }");

    /// <summary>
    /// Answers the probe through <paramref name="probe"/> when given one, and everything else from
    /// <paramref name="served"/>, the stock schema unless a test brings its own.
    /// </summary>
    sealed class ProbeFetcher(Func<JsonElement>? probe, ISchema? served = null) :
        IGraphQLFetcher
    {
        public ConcurrentQueue<string> Queries { get; } = new();

        public async IAsyncEnumerable<JsonElement> FetchAsync(
            GraphQLRequest request,
            IReadOnlyDictionary<string, string> headers,
            [EnumeratorCancellation] Cancel cancel)
        {
            Queries.Enqueue(request.Query);
            if (probe is not null &&
                request.Query == IntrospectionSupport.ProbeQuery)
            {
                yield return probe();
                yield break;
            }

            var result = await new DocumentExecuter().ExecuteAsync(new()
            {
                Schema = served ?? schema,
                Query = request.Query,
                CancellationToken = cancel
            });
            using var document = JsonDocument.Parse(new GraphQLSerializer().Serialize(result));
            yield return document.RootElement.Clone();
        }
    }

    sealed class NeverCalledFetcher :
        IGraphQLFetcher
    {
        public IAsyncEnumerable<JsonElement> FetchAsync(GraphQLRequest request, IReadOnlyDictionary<string, string> headers, Cancel cancel) =>
            throw new InvalidOperationException("The first fetcher is replaced before anything loads.");
    }

    static async Task<(BlazorQLIde Ide, string[] Queries)> Load(ProbeFetcher fetcher)
    {
        await using var context = new BunitContext();
        context.JSInterop.Mode = JSRuntimeMode.Loose;
        context.JSInterop.SetupModule("./_content/BlazorQL/blazorql.js");
        // Never answered: the editors stay uninitialised, which is all of Monaco this needs kept out.
        context.JSInterop.SetupVoid(_ => _.Identifier == "blazorMonaco.editor.create");

        var loaded = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var cut = context.Render<BlazorQLIde>(_ => _
            .Add(ide => ide.Fetcher, new NeverCalledFetcher())
            .Add(ide => ide.OnSchemaLoaded, () => loaded.TrySetResult()));

        cut.Render(_ => _.Add(ide => ide.Fetcher, fetcher));
        await loaded.Task.WaitAsync(TimeSpan.FromSeconds(10));

        return (cut.Instance, fetcher.Queries.ToArray());
    }

    static string Describe(string query) =>
        query == IntrospectionSupport.ProbeQuery ? "probe" :
        query == BlazorQLIde.IntrospectionQuery(IntrospectionSupport.None) ? "portable" :
        query == BlazorQLIde.IntrospectionQuery(IntrospectionSupport.All) ? "full" :
        "other";

    /// <summary>
    /// A listing claiming every addition, from a server that serves none of them: the chosen query
    /// is rejected, so the portable one follows.
    /// </summary>
    [Test]
    public async Task AListingThatClaimsTooMuchFallsBackToThePortableQuery()
    {
        var (ide, queries) = await Load(new(() => JsonDocument.Parse(FullListing).RootElement.Clone()));

        await Assert.That(queries.Select(Describe)).IsEquivalentTo(["probe", "full", "portable"], CollectionOrdering.Matching);
        await Assert.That(ide.Schema).IsNotNull();
    }

    /// <summary>
    /// A firewall or allow-list answering the unfamiliar probe with an HTML error page, which the
    /// HTTP fetcher raises: the load carries on as if nothing were listed.
    /// </summary>
    [Test]
    public async Task AProbeThatThrowsFallsBackToThePortableQuery()
    {
        var (ide, queries) = await Load(new(() =>
            throw new InvalidOperationException("The endpoint answered 403 with a non-JSON body: <html>")));

        await Assert.That(queries.Select(Describe)).IsEquivalentTo(["probe", "portable"], CollectionOrdering.Matching);
        await Assert.That(ide.Schema).IsNotNull();
    }

    /// <summary>
    /// An HttpClient timeout surfaces as a TaskCanceledException while the load itself is still
    /// live, so it is a failed probe like any other, not a cancelled load.
    /// </summary>
    [Test]
    public async Task AProbeThatTimesOutFallsBackToThePortableQuery()
    {
        var (ide, queries) = await Load(new(() =>
            throw new TaskCanceledException("The request was canceled due to the configured HttpClient.Timeout of 5 seconds elapsing.")));

        await Assert.That(queries.Select(Describe)).IsEquivalentTo(["probe", "portable"], CollectionOrdering.Matching);
        await Assert.That(ide.Schema).IsNotNull();
    }

    /// <summary>
    /// What the probe is for: a server with input-value deprecation and nothing else from the drafts.
    /// The portable query's plain args and inputFields would leave the deprecated members out of the
    /// schema altogether; the probed query keeps them, marked deprecated.
    /// </summary>
    [Test]
    public async Task DeprecatedArgumentsAndInputFieldsReachTheSchema()
    {
        var served = Schema.For(
            """
            type Query {
              value(current: Int, old: Int @deprecated(reason: "Use current.")): String
              find(filter: Filter): String
            }

            input Filter {
              name: String
              legacy: String @deprecated(reason: "Use name.")
            }
            """);
        served.Features.DeprecationOfInputValues = true;

        var (ide, queries) = await Load(new(null, served));

        await Assert.That(queries.Select(Describe)).IsEquivalentTo(["probe", "other"], CollectionOrdering.Matching);
        var index = ide.Schema!;
        var old = index.Field(index.Find("Query"), "value")!.Args.Single(_ => _.Name == "old");
        await Assert.That(old.IsDeprecated).IsTrue();
        await Assert.That(old.DeprecationReason).IsEqualTo("Use current.");
        var legacy = index.InputField(index.Find("Filter"), "legacy")!;
        await Assert.That(legacy.IsDeprecated).IsTrue();
        await Assert.That(legacy.DeprecationReason).IsEqualTo("Use name.");
    }
}
