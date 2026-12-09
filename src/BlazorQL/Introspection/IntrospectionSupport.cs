/// <summary>
/// Which of the introspection members later spec drafts added a server implements, read from its
/// own description of the introspection types before the schema is asked for.
/// </summary>
/// <remarks>
/// A server lacking one rejects the whole document rather than omitting the field, so the schema
/// query asks for each only where this says it exists. Each is judged on its own: a server with
/// input-value deprecation but no repeatable directives still gets its deprecations shown.
/// <para>
/// A server may answer a field its listing leaves out - GraphQL.NET serves isRepeatable when its
/// feature is on but never lists it - so a miss here costs that one member, never a rejection.
/// </para>
/// </remarks>
record IntrospectionSupport(
    bool SchemaDescription,
    bool SpecifiedByUrl,
    bool RepeatableDirectives,
    bool InputValueDeprecation,
    bool DirectiveArgumentDeprecation)
{
    public static IntrospectionSupport All { get; } = new(true, true, true, true, true);

    /// <summary>The published spec alone, which every server can answer.</summary>
    public static IntrospectionSupport None { get; } = new(false, false, false, false, false);

    /// <summary>
    /// Uses only <c>__type</c>, <c>fields</c> and <c>args</c>, which the spec has always had, so
    /// any server that allows introspection at all answers it.
    /// </summary>
    public const string ProbeQuery =
        """
        query IntrospectionSupport {
          schema: __type(name: "__Schema") { fields { name } }
          type: __type(name: "__Type") { fields { name args { name } } }
          field: __type(name: "__Field") { fields { name args { name } } }
          directive: __type(name: "__Directive") { fields { name args { name } } }
          inputValue: __type(name: "__InputValue") { fields { name } }
        }
        """;

    /// <summary>What the probe's result says the server has: <see cref="None"/> when it carries no answer.</summary>
    public static IntrospectionSupport Parse(JsonElement? payload)
    {
        if (payload is not {ValueKind: JsonValueKind.Object} document ||
            !document.TryGetProperty("data", out var data) ||
            data.ValueKind != JsonValueKind.Object)
        {
            return None;
        }

        return new(
            SchemaDescription: Field(data, "schema", "description") is not null,
            SpecifiedByUrl: Field(data, "type", "specifiedByURL") is not null,
            RepeatableDirectives: Field(data, "directive", "isRepeatable") is not null,
            InputValueDeprecation:
                Field(data, "inputValue", "isDeprecated") is not null &&
                Field(data, "inputValue", "deprecationReason") is not null &&
                HasArgument(data, "type", "inputFields", "includeDeprecated") &&
                HasArgument(data, "field", "args", "includeDeprecated"),
            // Judged apart: GraphQL.NET deprecates field arguments and input fields but has no
            // includeDeprecated on directive arguments.
            DirectiveArgumentDeprecation:
                Field(data, "inputValue", "isDeprecated") is not null &&
                HasArgument(data, "directive", "args", "includeDeprecated"));
    }

    static JsonElement? Field(JsonElement data, string type, string name)
    {
        if (!data.TryGetProperty(type, out var described) ||
            described.ValueKind != JsonValueKind.Object ||
            !described.TryGetProperty("fields", out var fields) ||
            fields.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var field in fields.EnumerateArray())
        {
            if (Named(field, name))
            {
                return field;
            }
        }

        return null;
    }

    static bool HasArgument(JsonElement data, string type, string field, string argument) =>
        Field(data, type, field) is { } found &&
        found.TryGetProperty("args", out var args) &&
        args.ValueKind == JsonValueKind.Array &&
        args.EnumerateArray().Any(_ => Named(_, argument));

    static bool Named(JsonElement element, string name) =>
        element.ValueKind == JsonValueKind.Object &&
        element.TryGetProperty("name", out var value) &&
        value.ValueKind == JsonValueKind.String &&
        value.ValueEquals(name);
}
