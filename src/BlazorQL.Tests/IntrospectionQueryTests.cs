/// <summary>
/// The introspection query has to work against a server that implements the spec as published,
/// not only one that has taken up the working drafts. GraphQL.NET is the common case for this
/// library and gates the drafts' members behind schema features that default to off, so the IDE
/// probes for each before asking for it.
/// </summary>
public class IntrospectionQueryTests
{
    // The members later drafts added, all of which a conforming server may legitimately lack.
    static readonly string[] draftMembers =
    [
        "specifiedByURL",
        "isRepeatable",
        "args(includeDeprecated: true)",
        "inputFields(includeDeprecated: true)"
    ];

    [Test]
    public async Task TheFullQueryAsksForTheDraftAdditions()
    {
        var query = BlazorQLIde.IntrospectionQuery(IntrospectionSupport.All);

        await Assert.That(draftMembers.Where(_ => !query.Contains(_))).IsEmpty();
        await Assert.That(query).Contains("__schema {\n    description");
    }

    /// <summary>
    /// A server rejects the whole document over one unknown field, so the portable query has to
    /// carry none of them.
    /// </summary>
    [Test]
    public async Task ThePortableQueryAsksForNoneOfThem()
    {
        var query = BlazorQLIde.IntrospectionQuery(IntrospectionSupport.None);

        await Assert.That(draftMembers.Where(query.Contains)).IsEmpty();
        // __InputValue is where the deprecation pair would sit, and it is the one the spec has
        // never had.
        var inputValue = query[query.IndexOf("fragment InputValue", StringComparison.Ordinal)..];
        await Assert.That(inputValue).DoesNotContain("isDeprecated");
    }

    /// <summary>What the drafts do not touch, and so must survive in the portable query.</summary>
    [Test]
    public async Task ThePortableQueryKeepsWhatTheSpecAlwaysHad()
    {
        var query = BlazorQLIde.IntrospectionQuery(IntrospectionSupport.None);

        await Assert.That(query).Contains("fields(includeDeprecated: true)");
        await Assert.That(query).Contains("enumValues(includeDeprecated: true)");
        await Assert.That(query).Contains("defaultValue");
        await Assert.That(query).Contains("possibleTypes");
    }

    /// <summary>
    /// Each addition is asked for on its own say-so, so one a server lacks costs only that one.
    /// </summary>
    [Test]
    public async Task EachAdditionAddsOnlyItsOwnMembers()
    {
        var none = IntrospectionSupport.None;
        await Assert.That(Added(none with {RepeatableDirectives = true})).IsEquivalentTo(["isRepeatable"]);
        await Assert.That(Added(none with {SpecifiedByUrl = true})).IsEquivalentTo(["specifiedByURL"]);
        await Assert.That(Added(none with {InputValueDeprecation = true}))
            .IsEquivalentTo(["args(includeDeprecated: true)", "inputFields(includeDeprecated: true)"]);
        // Directive arguments only when the server has that list too.
        await Assert.That(DirectiveArgs(none with {InputValueDeprecation = true})).IsEqualTo("args { ...InputValue }");
        await Assert.That(DirectiveArgs(none with {InputValueDeprecation = true, DirectiveArgumentDeprecation = true}))
            .IsEqualTo("args(includeDeprecated: true) { ...InputValue }");
        await Assert.That(BlazorQLIde.IntrospectionQuery(none with {SchemaDescription = true}))
            .Contains("__schema {\n    description");
    }

    static string DirectiveArgs(IntrospectionSupport support)
    {
        var query = BlazorQLIde.IntrospectionQuery(support);
        var start = query.IndexOf("args", query.IndexOf("locations", StringComparison.Ordinal), StringComparison.Ordinal);
        return query[start..(query.IndexOf('}', start) + 1)];
    }

    static string[] Added(IntrospectionSupport support)
    {
        var query = BlazorQLIde.IntrospectionQuery(support);
        return draftMembers.Where(query.Contains).ToArray();
    }

    /// <summary>Every member the probe looks for, under the name the spec drafts give it.</summary>
    [Test]
    public async Task AFullListingMeansEveryAddition()
    {
        using var listing = JsonDocument.Parse(IntrospectionFallbackTests.FullListing);

        await Assert.That(IntrospectionSupport.Parse(listing.RootElement)).IsEqualTo(IntrospectionSupport.All);
    }

    /// <summary>
    /// An answer with data and errors, one alias nulled: each addition is judged from its own part,
    /// so losing the directive listing costs only what the directive listing would have shown.
    /// </summary>
    [Test]
    public async Task APartialAnswerKeepsWhatItShows()
    {
        var listing = System.Text.Json.Nodes.JsonNode.Parse(IntrospectionFallbackTests.FullListing)!;
        listing["data"]!["directive"] = null;
        listing["errors"] = new System.Text.Json.Nodes.JsonArray(
            new System.Text.Json.Nodes.JsonObject { ["message"] = "Not authorized for __Directive." });
        using var document = JsonDocument.Parse(listing.ToJsonString());

        await Assert.That(IntrospectionSupport.Parse(document.RootElement)).IsEqualTo(
            IntrospectionSupport.All with
            {
                RepeatableDirectives = false,
                DirectiveArgumentDeprecation = false
            });
    }

    [Test]
    public async Task NoAnswerMeansThePortableQuery()
    {
        await Assert.That(IntrospectionSupport.Parse(null)).IsEqualTo(IntrospectionSupport.None);

        using var refused = JsonDocument.Parse("""{"errors":[{"message":"Access denied."}]}""");
        await Assert.That(IntrospectionSupport.Parse(refused.RootElement)).IsEqualTo(IntrospectionSupport.None);
    }

    /// <summary>
    /// The probe and the query it chooses, run against GraphQL.NET as configured in the wild: with
    /// its defaults, with every feature on, and with input-value deprecation alone, which is the
    /// case an all-or-nothing retry lost - the server has the deprecations, but rejecting
    /// isRepeatable used to take them out of the fallback too.
    /// <para>
    /// GraphQL.NET answers isRepeatable when its feature is on but leaves it out of __Directive's
    /// listed fields, and has neither specifiedByURL nor includeDeprecated on directive arguments,
    /// so the probe finds none of those whatever the features say.
    /// </para>
    /// </summary>
    [Test]
    [Arguments(false, false)]
    [Arguments(true, true)]
    [Arguments(false, true)]
    public async Task TheProbedQueryIsNeverRejected(bool repeatableDirectives, bool deprecationOfInputValues)
    {
        var schema = Schema.For(
            """
            type Query {
              value(current: Int): String
            }
            """);
        schema.Features.RepeatableDirectives = repeatableDirectives;
        schema.Features.DeprecationOfInputValues = deprecationOfInputValues;

        var support = IntrospectionSupport.Parse(await Execute(schema, IntrospectionSupport.ProbeQuery));

        await Assert.That(support).IsEqualTo(
            IntrospectionSupport.None with
            {
                SchemaDescription = true,
                InputValueDeprecation = deprecationOfInputValues
            });

        var result = await Execute(schema, BlazorQLIde.IntrospectionQuery(support));
        await Assert.That(result.TryGetProperty("errors", out _)).IsFalse();
        await Assert.That(SchemaIndex.Parse(result)).IsNotNull();
    }

    static async Task<JsonElement> Execute(ISchema schema, string query)
    {
        var result = await new DocumentExecuter().ExecuteAsync(new()
        {
            Schema = schema,
            Query = query
        });

        return JsonDocument.Parse(new GraphQLSerializer().Serialize(result)).RootElement.Clone();
    }
}
