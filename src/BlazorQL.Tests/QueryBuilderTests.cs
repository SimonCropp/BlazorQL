using GraphQLParser.AST;

/// <summary>
/// The query builder's edits, over <see cref="BuilderSchema"/>. Every edit is a splice, so each
/// expectation is the whole document — what changed, and that nothing else did.
/// </summary>
public class QueryBuilderTests
{
    // Per test, not shared: see BuilderSchema.Create.
    readonly SchemaIndex schema = BuilderSchema.Create();

    /// <summary>Steps written as the pane shows them: a field by name, an inline fragment as <c>...Type</c>.</summary>
    static BuilderStep[] Path(params string[] steps) =>
    [
        .. steps.Select(_ => _.StartsWith("...", StringComparison.Ordinal)
            ? BuilderStep.Fragment(_[3..])
            : BuilderStep.Field(_))
    ];

    string? Toggle(string text, params string[] path) =>
        QueryBuilder.ToggleSelection(schema, text, 0, Path(path));

    // ---- Selecting fields ----

    // A composite field goes in with LeafFiller's choice of members, and in the order the schema
    // declares the fields rather than at the end.
    [Test]
    public async Task AddsAFieldInSchemaOrder() =>
        await Assert.That(Toggle(
                """
                query Q {
                  version
                }
                """,
                "viewer"))
            .IsEqualTo(
                """
                query Q {
                  viewer {
                    id
                  }
                  version
                }
                """);

    [Test]
    public async Task AppendsAFieldTheSchemaDeclaresLast() =>
        await Assert.That(Toggle(
                """
                {
                  viewer {
                    id
                  }
                }
                """,
                "version"))
            .IsEqualTo(
                """
                {
                  viewer {
                    id
                  }
                  version
                }
                """);

    [Test]
    public async Task RemovesASelectedField() =>
        await Assert.That(Toggle(
                """
                {
                  viewer {
                    id
                  }
                  version
                }
                """,
                "version"))
            .IsEqualTo(
                """
                {
                  viewer {
                    id
                  }
                }
                """);

    // Required arguments go in with placeholders. No value of an ID can be guessed, so its placeholder
    // is null, which the editor marks as still to fill in.
    [Test]
    public async Task AddsTheArgumentsAFieldCannotDoWithout() =>
        await Assert.That(Toggle(
                """
                {
                  version
                }
                """,
                "user"))
            .IsEqualTo(
                """
                {
                  user(id: null) {
                    id
                  }
                  version
                }
                """);

    // An empty string looked like a value and passed the validator, so only the server said no.
    // Null on a required argument is an error the editor shows, and the one error the field brings.
    [Test]
    public async Task ARequiredIdIsLeftForTheEditorToMark()
    {
        var text = Toggle("{ version }", "user")!;

        var errors = new SchemaValidator(schema)
            .Validate(DocumentInfo.Parse(text))
            .Where(_ => _.IsError)
            .Select(_ => _.Message)
            .ToList();

        await Assert.That(errors).IsEquivalentTo(["Expected value of type \"ID!\", found null."]);
    }

    // The variable a required ID becomes goes into the variables document as null too, which the
    // variables editor marks in the same way.
    [Test]
    public async Task ARequiredIdVariableGoesIntoTheVariablesAsNull()
    {
        var before = "query Q { user(id: null) { id } }";
        var after = QueryBuilder.ToggleVariable(schema, before, 0, Path("user"), "id")!;

        await Assert.That(after).IsEqualTo("query Q($id: ID!) { user(id: $id) { id } }");
        await Assert.That(VariablesAfter(before, after, "")).IsEqualTo(
            """
            {
              "id": null
            }
            """.ReplaceLineEndings("\n"));
    }

    // A connection has no id of its own, so the default reaches through edges and node to one.
    [Test]
    public async Task ReachesThroughAConnectionForItsDefault() =>
        await Assert.That(Toggle(
                """
                {
                  viewer {
                    id
                  }
                }
                """,
                "viewer",
                "friends"))
            .IsEqualTo(
                """
                {
                  viewer {
                    id
                    friends {
                      edges {
                        node {
                          id
                        }
                      }
                    }
                  }
                }
                """);

    // Unchecking a field's last member leaves the field, which is still chosen: the validator says
    // what it lacks, and running fills it in. Braces around nothing would not parse.
    [Test]
    public async Task LeavesAFieldBareWhenItsLastMemberGoes() =>
        await Assert.That(Toggle(
                """
                {
                  viewer {
                    id
                  }
                }
                """,
                "viewer",
                "id"))
            .IsEqualTo(
                """
                {
                  viewer
                }
                """);

    [Test]
    public async Task GivesABareFieldBracesForItsFirstMember() =>
        await Assert.That(Toggle(
                """
                {
                  viewer
                }
                """,
                "viewer",
                "name"))
            .IsEqualTo(
                """
                {
                  viewer {
                    name
                  }
                }
                """);

    // An operation with nothing selected is no operation; the one beside it closes up to a single
    // blank line as before.
    [Test]
    public async Task RemovesAnOperationWhenItsLastFieldGoes() =>
        await Assert.That(Toggle(
                """
                query A {
                  version
                }

                query B {
                  viewer {
                    id
                  }
                }

                """,
                "version"))
            .IsEqualTo(
                """
                query B {
                  viewer {
                    id
                  }
                }

                """);

    // A field selected twice under two aliases is one checked box, and one click takes both.
    [Test]
    public async Task RemovesEveryAliasOfAField() =>
        await Assert.That(Toggle(
                """
                {
                  first: user(id: "1") {
                    id
                  }
                  second: user(id: "2") {
                    id
                  }
                  version
                }
                """,
                "user"))
            .IsEqualTo(
                """
                {
                  version
                }
                """);

    // A comment just before a closing brace attaches to nothing, so a reprint would lose it. A
    // splice never touches it.
    [Test]
    public async Task KeepsACommentNoNodeOwns() =>
        await Assert.That(Toggle(
                """
                {
                  viewer {
                    id
                  }
                  # the version, for the footer
                }
                """,
                "version"))
            .IsEqualTo(
                """
                {
                  viewer {
                    id
                  }
                  # the version, for the footer
                  version
                }
                """);

    // The comment above a field describes it, so it goes when the field does.
    [Test]
    public async Task TakesAFieldsCommentWithIt() =>
        await Assert.That(Toggle(
                """
                {
                  # who is asking
                  viewer {
                    id
                  }
                  version
                }
                """,
                "viewer"))
            .IsEqualTo(
                """
                {
                  version
                }
                """);

    [Test]
    public async Task WritesIntoASetLaidOutOnOneLine() =>
        await Assert.That(Toggle("{ version }", "viewer"))
            .IsEqualTo("{ viewer { id } version }");

    [Test]
    public async Task RemovesFromASetLaidOutOnOneLine() =>
        await Assert.That(Toggle("{ viewer { id } version }", "viewer"))
            .IsEqualTo("{ version }");

    [Test]
    public async Task FollowsTheIndentationTheDocumentUses() =>
        await Assert.That(Toggle(
                """
                query {
                    version
                }
                """,
                "viewer"))
            .IsEqualTo(
                """
                query {
                    viewer {
                        id
                    }
                    version
                }
                """);

    // Only what an edit touches changes: a hand-laid-out field elsewhere stays as written.
    [Test]
    public async Task LeavesTheRestOfTheDocumentAsWritten()
    {
        var text =
            """
            {
              users(first: 2,   role: ADMIN) { id name }
              version
            }
            """;

        await Assert.That(Toggle(text, "viewer"))
            .IsEqualTo(
                """
                {
                  users(first: 2,   role: ADMIN) { id name }
                  viewer {
                    id
                  }
                  version
                }
                """);
    }

    [Test]
    public async Task ReturnsNullForAPathThatNoLongerResolves() =>
        await Assert.That(Toggle("{ version }", "viewer", "name")).IsNull();

    [Test]
    public async Task ReturnsNullForTextThatDoesNotParse() =>
        await Assert.That(Toggle("{ version", "viewer")).IsNull();

    [Test]
    public async Task ReturnsNullForAFieldTheSchemaDoesNotHave() =>
        await Assert.That(Toggle("{ version }", "missing")).IsNull();

    // ---- Abstract types ----

    // A union has no fields of its own, so a new union field selects __typename, and its members are
    // reached through inline fragments.
    [Test]
    public async Task SelectsAUnionMemberThroughAnInlineFragment()
    {
        var added = Toggle(
            """
            {
              version
            }
            """,
            "search")!;

        await Assert.That(added).IsEqualTo(
            """
            {
              search(term: "") {
                __typename
              }
              version
            }
            """);

        await Assert.That(Toggle(added, "search", "...User")).IsEqualTo(
            """
            {
              search(term: "") {
                __typename
                ... on User {
                  id
                }
              }
              version
            }
            """);
    }

    // An inline fragment emptied of its last member goes, rather than leaving braces around nothing.
    [Test]
    public async Task RemovesAnInlineFragmentWithItsLastMember() =>
        await Assert.That(Toggle(
                """
                {
                  search(term: "x") {
                    __typename
                    ... on User {
                      id
                    }
                  }
                }
                """,
                "search",
                "...User",
                "id"))
            .IsEqualTo(
                """
                {
                  search(term: "x") {
                    __typename
                  }
                }
                """);

    [Test]
    public async Task SelectsAnInterfaceFieldDirectly() =>
        await Assert.That(Toggle(
                """
                {
                  node(id: "1") {
                    __typename
                  }
                }
                """,
                "node",
                "id"))
            .IsEqualTo(
                """
                {
                  node(id: "1") {
                    id
                    __typename
                  }
                }
                """);

    // ---- Fragments ----

    [Test]
    public async Task SpreadsAFragmentAndTakesItOutAgain()
    {
        var text =
            """
            {
              viewer {
                id
              }
            }

            fragment UserFields on User {
              name
            }
            """;

        var spread = QueryBuilder.ToggleSpread(schema, text, 0, Path("viewer"), "UserFields");
        await Assert.That(spread).IsEqualTo(
            """
            {
              viewer {
                id
                ...UserFields
              }
            }

            fragment UserFields on User {
              name
            }
            """);

        await Assert.That(QueryBuilder.ToggleSpread(schema, spread!, 0, Path("viewer"), "UserFields")).IsEqualTo(text);
    }

    // A fragment is a selection set on its type condition, edited the same way as an operation.
    [Test]
    public async Task EditsAFragmentDefinition() =>
        await Assert.That(QueryBuilder.ToggleSelection(
                schema,
                """
                {
                  viewer {
                    ...UserFields
                  }
                }

                fragment UserFields on User {
                  name
                }
                """,
                1,
                Path("id")))
            .IsEqualTo(
                """
                {
                  viewer {
                    ...UserFields
                  }
                }

                fragment UserFields on User {
                  id
                  name
                }
                """);

    // ---- Arguments ----

    string? ToggleArgument(string text, string[] path, params string[] input) =>
        QueryBuilder.ToggleArgument(schema, text, 0, Path(path), input);

    string? SetArgument(string text, string[] path, string[] input, GraphQLValue value) =>
        QueryBuilder.SetArgument(schema, text, 0, Path(path), input, value);

    [Test]
    public async Task SwitchesAnArgumentOnWithAPlaceholder() =>
        await Assert.That(ToggleArgument("{ users { id } }", ["users"], "role"))
            .IsEqualTo("{ users(role: ADMIN) { id } }");

    // Arguments go in the order the schema declares them, wherever the click came from.
    [Test]
    public async Task PutsAnArgumentInSchemaOrder() =>
        await Assert.That(ToggleArgument("{ users(role: ADMIN) { id } }", ["users"], "first"))
            .IsEqualTo("{ users(first: 0, role: ADMIN) { id } }");

    // The last argument takes its parentheses with it: empty ones do not parse.
    [Test]
    public async Task TakesTheParenthesesWithTheLastArgument() =>
        await Assert.That(ToggleArgument("{ users(role: ADMIN) { id } }", ["users"], "role"))
            .IsEqualTo("{ users { id } }");

    [Test]
    public async Task TakesAnArgumentWithTheSeparatorAfterIt() =>
        await Assert.That(ToggleArgument("{ users(first: 1, role: ADMIN) { id } }", ["users"], "first"))
            .IsEqualTo("{ users(role: ADMIN) { id } }");

    [Test]
    public async Task TakesTheLastArgumentWithTheSeparatorBeforeIt() =>
        await Assert.That(ToggleArgument("{ users(first: 1, role: ADMIN) { id } }", ["users"], "role"))
            .IsEqualTo("{ users(first: 1) { id } }");

    [Test]
    public async Task KeepsArgumentsOneToALineWhereTheyWereWritten() =>
        await Assert.That(ToggleArgument(
                """
                {
                  users(
                    first: 1
                    role: ADMIN
                  ) {
                    id
                  }
                }
                """,
                ["users"],
                "filter"))
            .IsEqualTo(
                """
                {
                  users(
                    first: 1
                    filter: {required: ""}
                    role: ADMIN
                  ) {
                    id
                  }
                }
                """);

    // An input object's placeholder carries its required members, so it validates as it stands.
    [Test]
    public async Task GivesAnInputObjectItsRequiredMembers() =>
        await Assert.That(ToggleArgument("{ users { id } }", ["users"], "filter"))
            .IsEqualTo("""{ users(filter: {required: ""}) { id } }""");

    [Test]
    public async Task SwitchesAnInputFieldOn() =>
        await Assert.That(ToggleArgument("""{ users(filter: {required: ""}) { id } }""", ["users"], "filter", "age"))
            .IsEqualTo("""{ users(filter: {age: {min: 0}, required: ""}) { id } }""");

    // The last member of an object leaves the object empty, which parses, rather than taking the
    // argument with it.
    [Test]
    public async Task LeavesAnObjectEmptyWhenItsLastFieldGoes() =>
        await Assert.That(ToggleArgument("""{ users(filter: {required: ""}) { id } }""", ["users"], "filter", "required"))
            .IsEqualTo("{ users(filter: {}) { id } }");

    [Test]
    public async Task SetsAValue() =>
        await Assert.That(SetArgument("{ users(first: 1) { id } }", ["users"], ["first"], new GraphQLIntValue(25)))
            .IsEqualTo("{ users(first: 25) { id } }");

    [Test]
    public async Task EscapesAStringValue() =>
        await Assert.That(SetArgument("""{ user(id: "") { id } }""", ["user"], ["id"], new GraphQLStringValue("a\"b\\c")))
            .IsEqualTo("""{ user(id: "a\"b\\c") { id } }""");

    [Test]
    public async Task SetsAValueThatWasNotThere() =>
        await Assert.That(SetArgument("{ users { id } }", ["users"], ["role"], new GraphQLEnumValue(new("EDITOR"))))
            .IsEqualTo("{ users(role: EDITOR) { id } }");

    [Test]
    public async Task SetsAValueInsideAnInputObject() =>
        await Assert.That(SetArgument("""{ users(filter: {required: ""}) { id } }""", ["users"], ["filter", "required"], new GraphQLStringValue("yes")))
            .IsEqualTo("""{ users(filter: {required: "yes"}) { id } }""");

    [Test]
    public async Task ReportsNoChangeForTheValueAlreadyWritten() =>
        await Assert.That(SetArgument("{ users(first: 1) { id } }", ["users"], ["first"], new GraphQLIntValue(1)))
            .IsNull();

    // ---- Literals ----

    [Test]
    [Arguments("Int", "12", "12")]
    [Arguments("Int", " -3 ", "-3")]
    [Arguments("Int", "1.5", null)]
    [Arguments("Int", "99999999999", null)]
    [Arguments("Int", "012", null)]
    [Arguments("Float", "1.5e3", "1.5e3")]
    [Arguments("Float", "2", "2")]
    [Arguments("Float", "two", null)]
    [Arguments("Boolean", "true", "true")]
    [Arguments("Boolean", "yes", null)]
    [Arguments("Role", "EDITOR", "EDITOR")]
    [Arguments("Role", "NOPE", null)]
    [Arguments("ID", "42", "\"42\"")]
    [Arguments("String", "say \"hi\"", "\"say \\\"hi\\\"\"")]
    public async Task ReadsAnInputAsALiteral(string type, string input, string? expected)
    {
        var literal = QueryBuilder.Literal(schema, new() {Kind = "SCALAR", Name = type}, input);

        await Assert.That(literal is null ? null : QueryBuilder.Print(literal)).IsEqualTo(expected);
    }

    /// <summary>
    /// An emptied box is no value. Only a String is ever an empty string: anything else that travels
    /// as one is null when optional, and refused when required, rather than written as a value the
    /// server would refuse.
    /// </summary>
    [Test]
    [Arguments("ID", false, "", "null")]
    [Arguments("ID", false, "  ", "null")]
    [Arguments("ID", true, "", null)]
    [Arguments("String", false, "", "\"\"")]
    [Arguments("String", true, "", "\"\"")]
    public async Task AnEmptyBoxIsNoValue(string type, bool required, string input, string? expected)
    {
        var scalar = new TypeRef {Kind = "SCALAR", Name = type};
        var typeRef = scalar;
        if (required)
        {
            typeRef = new() {Kind = "NON_NULL", OfType = scalar};
        }

        var literal = QueryBuilder.Literal(schema, typeRef, input);

        await Assert.That(literal is null ? null : QueryBuilder.Print(literal)).IsEqualTo(expected);
    }

    /// <summary>
    /// Custom scalars the servers in common use define, numeric and not: GraphQL.NET's and Hot
    /// Chocolate's, graphql-scalars', and Hasura's, which takes Postgres's lowercase names.
    /// </summary>
    static readonly SchemaIndex customScalars = ContextScannerTests.Parse(
        $$"""
        {
          "__schema": {
            "queryType": {"name": "Query"},
            "types": [
              {"kind": "OBJECT", "name": "Query", "fields": [
                {"name": "pick", "type": {"kind": "SCALAR", "name": "String"}, "isDeprecated": false, "args": [
                  {"name": "first", "type": {"kind": "SCALAR", "name": "Long"}, "isDeprecated": false},
                  {"name": "since", "type": {"kind": "SCALAR", "name": "DateTime"}, "isDeprecated": false}
                ]}
              ]},
              {{string.Join(",\n      ", new[]
              {
                  "Long", "BigInt", "Short", "UInt", "ULong", "Int64", "SafeInt", "NonNegativeInt", "UnsignedLong",
                  "bigint", "smallint", "int4", "Decimal", "BigDecimal", "PositiveFloat", "Double", "numeric", "float8",
                  "String", "DateTime", "Point", "Longitude", "PhoneNumber", "Interval", "Byte", "UUID"
              }.Select(_ => $$"""{"kind": "SCALAR", "name": "{{_}}"}"""))}}
            ]
          }
        }
        """);

    /// <summary>
    /// A custom scalar whose name says it is numeric takes a number, which is what its server parses:
    /// <c>first: "20"</c> for a Long is refused. Whatever the name, text that is not a number stays a
    /// string, and every other custom scalar keeps taking the text as a string.
    /// </summary>
    [Test]
    [Arguments("Long", "20", "20")]
    [Arguments("Long", "-9007199254740993", "-9007199254740993")]
    [Arguments("BigInt", "123456789012345678901234567890", "123456789012345678901234567890")]
    [Arguments("Short", "7", "7")]
    [Arguments("UInt", "7", "7")]
    [Arguments("ULong", "7", "7")]
    [Arguments("Int64", "7", "7")]
    [Arguments("SafeInt", "7", "7")]
    [Arguments("NonNegativeInt", "7", "7")]
    [Arguments("UnsignedLong", "7", "7")]
    [Arguments("bigint", "7", "7")]
    [Arguments("smallint", "7", "7")]
    [Arguments("int4", "7", "7")]
    [Arguments("Long", "1.5", "\"1.5\"")]
    [Arguments("Long", "abc", "\"abc\"")]
    [Arguments("Decimal", "19.99", "19.99")]
    [Arguments("Decimal", "20", "20")]
    [Arguments("BigDecimal", "1e400", "1e400")]
    [Arguments("PositiveFloat", "0.5", "0.5")]
    [Arguments("Double", "2.5", "2.5")]
    [Arguments("numeric", "2.5", "2.5")]
    [Arguments("float8", "2.5", "2.5")]
    [Arguments("Decimal", "lots", "\"lots\"")]
    [Arguments("DateTime", "2024", "\"2024\"")]
    [Arguments("Point", "12", "\"12\"")]
    [Arguments("Longitude", "12", "\"12\"")]
    [Arguments("PhoneNumber", "5551234", "\"5551234\"")]
    [Arguments("Interval", "12", "\"12\"")]
    [Arguments("Byte", "12", "\"12\"")]
    [Arguments("UUID", "12", "\"12\"")]
    public async Task ANumericCustomScalarTakesANumber(string type, string input, string expected)
    {
        var literal = QueryBuilder.Literal(customScalars, new() {Kind = "SCALAR", Name = type}, input);

        await Assert.That(QueryBuilder.Print(literal!)).IsEqualTo(expected);
    }

    /// <summary>
    /// The placeholder an argument is switched on with is a number too. Any other custom scalar's is
    /// null, not an empty string: no value of a date or a UUID can be guessed, and an empty string is
    /// one its server refuses.
    /// </summary>
    [Test]
    [Arguments("Long", "0")]
    [Arguments("bigint", "0")]
    [Arguments("Decimal", "0.0")]
    [Arguments("DateTime", "null")]
    [Arguments("UUID", "null")]
    [Arguments("String", "\"\"")]
    public async Task ANumericCustomScalarsPlaceholderIsANumber(string type, string expected) =>
        await Assert.That(QueryBuilder.Print(QueryBuilder.DefaultValue(customScalars, new() {Kind = "SCALAR", Name = type})))
            .IsEqualTo(expected);

    [Test]
    public async Task SwitchingOnADateArgumentWritesNull() =>
        await Assert.That(QueryBuilder.ToggleArgument(customScalars, "{ pick }", 0, Path("pick"), ["since"]))
            .IsEqualTo("{ pick(since: null) }");

    /// <summary>An emptied box for a custom scalar, numeric or not, is no value rather than "".</summary>
    [Test]
    [Arguments("DateTime")]
    [Arguments("UUID")]
    [Arguments("Long")]
    public async Task AnEmptyBoxForACustomScalarIsNull(string type) =>
        await Assert.That(QueryBuilder.Print(QueryBuilder.Literal(customScalars, new() {Kind = "SCALAR", Name = type}, "")!))
            .IsEqualTo("null");

    [Test]
    public async Task SwitchingOnANumericCustomScalarArgumentWritesANumber() =>
        await Assert.That(QueryBuilder.ToggleArgument(customScalars, "{ pick }", 0, Path("pick"), ["first"]))
            .IsEqualTo("{ pick(first: 0) }");

    // A list is typed as its items separated by commas; one bad item refuses the lot.
    [Test]
    [Arguments("ID", "1, 2 ,3", """["1", "2", "3"]""")]
    [Arguments("ID", "", "[]")]
    [Arguments("Role", "ADMIN,EDITOR", "[ADMIN, EDITOR]")]
    [Arguments("Role", "ADMIN, NOPE", null)]
    public async Task ReadsAListInputAsALiteral(string type, string input, string? expected)
    {
        TypeRef listType = new()
        {
            Kind = "LIST",
            OfType = new()
            {
                Kind = "NON_NULL",
                OfType = new() {Kind = "SCALAR", Name = type}
            }
        };
        var literal = QueryBuilder.Literal(schema, listType, input);

        await Assert.That(literal is null ? null : QueryBuilder.Print(literal)).IsEqualTo(expected);
    }

    // A single item would pass input coercion, but reads as the wrong type.
    [Test]
    public async Task SwitchesAListArgumentOnAsAnEmptyList() =>
        await Assert.That(ToggleArgument("{ users { id } }", ["users"], "ids"))
            .IsEqualTo("{ users(ids: []) { id } }");

    [Test]
    public async Task ShowsAListAsItsItemsSeparatedByCommas() =>
        await Assert.That(QueryBuilder.Display(QueryBuilder.Literal(schema, new() {Kind = "LIST", OfType = new() {Kind = "SCALAR", Name = "ID"}}, "a,b")!))
            .IsEqualTo("a, b");

    // ---- Variables ----

    // The literal becomes the variable's default, so the operation asks what it asked before.
    [Test]
    public async Task TurnsALiteralIntoAVariableAndBack()
    {
        var text =
            """
            query Q {
              user(id: "7") {
                id
              }
            }
            """;

        var variable = QueryBuilder.ToggleVariable(schema, text, 0, Path("user"), "id");
        await Assert.That(variable).IsEqualTo(
            """
            query Q($id: ID! = "7") {
              user(id: $id) {
                id
              }
            }
            """);

        await Assert.That(QueryBuilder.ToggleVariable(schema, variable!, 0, Path("user"), "id")).IsEqualTo(text);
    }

    // The shorthand query has no keyword to hang a variable list on, so it takes one.
    [Test]
    public async Task GivesTheShorthandQueryAKeywordForItsVariable() =>
        await Assert.That(QueryBuilder.ToggleVariable(schema, """{ user(id: "7") { id } }""", 0, Path("user"), "id"))
            .IsEqualTo("""query ($id: ID! = "7") { user(id: $id) { id } }""");

    [Test]
    public async Task NamesAVariableAfterItsFieldWhenTheArgumentsNameIsTaken() =>
        await Assert.That(QueryBuilder.ToggleVariable(schema, """query Q($id: ID) { node(id: $id) { id } user(id: "7") { id } }""", 0, Path("user"), "id"))
            .IsEqualTo("""query Q($id: ID, $userId: ID! = "7") { node(id: $id) { id } user(id: $userId) { id } }""");

    // Removing the only reader of a variable takes the declaration too: an unused variable is a
    // validation error of its own.
    [Test]
    public async Task TakesOutTheDeclarationARemovedFieldWasTheLastToRead() =>
        await Assert.That(Toggle(
                """
                query Q($id: ID!) {
                  user(id: $id) {
                    id
                  }
                  version
                }
                """,
                "user"))
            .IsEqualTo(
                """
                query Q {
                  version
                }
                """);

    // A variable declared ahead of the field that will read it is work in progress, not an orphan.
    [Test]
    public async Task LeavesAVariableNothingHasReadYet() =>
        await Assert.That(Toggle(
                """
                query Q($later: Int) {
                  version
                }
                """,
                "viewer"))
            .IsEqualTo(
                """
                query Q($later: Int) {
                  viewer {
                    id
                  }
                  version
                }
                """);

    [Test]
    public async Task HasNoVariablesForAFragment() =>
        await Assert.That(QueryBuilder.ToggleVariable(schema, """fragment F on Query { user(id: "1") { id } }""", 0, Path("user"), "id"))
            .IsNull();

    // ---- Trailing comments ----
    //
    // The parser's end for a node runs on through a comment that follows it on the line, and the
    // line break after. A splice that trusts that end merges the line into the next one and takes the
    // comment with it, so each edit below sits next to one.

    [Test]
    public async Task SettingAValueKeepsTheCommentAfterIt() =>
        await Assert.That(SetArgument(
                """
                {
                  users(first: 1 # page size
                  ) {
                    id
                  }
                }
                """,
                ["users"],
                ["first"],
                new GraphQLIntValue(25)))
            .IsEqualTo(
                """
                {
                  users(first: 25 # page size
                  ) {
                    id
                  }
                }
                """);

    [Test]
    public async Task TurningAValueIntoAVariableKeepsTheCommentAfterIt() =>
        await Assert.That(QueryBuilder.ToggleVariable(
                schema,
                """
                query Q {
                  user(id: "7" # who
                  ) {
                    id
                  }
                }
                """,
                0,
                Path("user"),
                "id"))
            .IsEqualTo(
                """
                query Q($id: ID! = "7") {
                  user(id: $id # who
                  ) {
                    id
                  }
                }
                """);

    [Test]
    public async Task AddingAFieldAfterACommentedOneKeepsBothLines() =>
        await Assert.That(Toggle(
                """
                {
                  viewer {
                    id # the key
                  }
                }
                """,
                "viewer",
                "name"))
            .IsEqualTo(
                """
                {
                  viewer {
                    id # the key
                    name
                  }
                }
                """);

    [Test]
    public async Task OpeningACommentedFieldKeepsItsComment() =>
        await Assert.That(Toggle(
                """
                {
                  viewer # me
                  version
                }
                """,
                "viewer",
                "name"))
            .IsEqualTo(
                """
                {
                  viewer {
                    name
                  } # me
                  version
                }
                """);

    [Test]
    public async Task RemovingTheLastArgumentKeepsTheCommentAfterIt() =>
        await Assert.That(ToggleArgument(
                """
                {
                  users(first: 1) # one page
                  {
                    id
                  }
                }
                """,
                ["users"],
                "first"))
            .IsEqualTo(
                """
                {
                  users # one page
                  {
                    id
                  }
                }
                """);

    /// <summary>A comment on the field's own line is the field's, and goes with it.</summary>
    [Test]
    public async Task UncheckingAFieldTakesItsTrailingComment() =>
        await Assert.That(Toggle(
                """
                {
                  viewer {
                    id
                  }
                  version # the build
                }
                """,
                "version"))
            .IsEqualTo(
                """
                {
                  viewer {
                    id
                  }
                }
                """);

    /// <summary>A hash inside a string is text, not a comment, and is no reason to stop early.</summary>
    [Test]
    public async Task AHashInsideAStringIsNotAComment() =>
        await Assert.That(SetArgument(
                """
                {
                  user(id: "#7") {
                    id
                  }
                }
                """,
                ["user"],
                ["id"],
                new GraphQLStringValue("8")))
            .IsEqualTo(
                """
                {
                  user(id: "8") {
                    id
                  }
                }
                """);

    // ---- Orphaned variables ----

    /// <summary>
    /// Unchecking an inline fragment's last field takes the fragment out, directives and all. A
    /// variable only its directive read is left declared and unused, which the server refuses.
    /// </summary>
    [Test]
    public async Task EmptyingADirectedInlineFragmentDropsTheVariableItsDirectiveRead() =>
        await Assert.That(Toggle(
                "query Q($show: Boolean!) { viewer { name ... on User @include(if: $show) { id } } }",
                "viewer", "...User", "id"))
            .IsEqualTo("query Q { viewer { name } }");

    /// <summary>
    /// An edit inside a fragment definition reaches every operation that spreads it. The variable a
    /// removed field read is declared by the operation, not the fragment.
    /// </summary>
    [Test]
    public async Task RemovingAFieldInAFragmentDropsTheOperationsVariable() =>
        await Assert.That(QueryBuilder.ToggleSelection(
                schema,
                """
                query Q($first: Int) { viewer { ...F } }
                fragment F on User { name friends(first: $first) { edges { node { id } } } }
                """,
                1,
                Path("friends")))
            .IsEqualTo(
                """
                query Q { viewer { ...F } }
                fragment F on User { name }
                """);

    /// <summary>Every operation spreading the fragment, each dropping only its own orphan.</summary>
    [Test]
    public async Task RemovingAFieldInAFragmentDropsTheVariableFromEachOperationSpreadingIt() =>
        await Assert.That(QueryBuilder.ToggleSelection(
                schema,
                """
                query A($first: Int) { viewer { ...F } }
                query B($first: Int, $id: ID!) { user(id: $id) { ...F } }
                fragment F on User { name friends(first: $first) { edges { node { id } } } }
                """,
                2,
                Path("friends")))
            .IsEqualTo(
                """
                query A { viewer { ...F } }
                query B($id: ID!) { user(id: $id) { ...F } }
                fragment F on User { name }
                """);

    /// <summary>
    /// Turning an input object into a variable replaces the object, and the variables it held with
    /// it, so their declarations go too.
    /// </summary>
    [Test]
    public async Task TurningAnObjectIntoAVariableDropsTheVariablesItHeld()
    {
        var edited = QueryBuilder.ToggleVariable(
            schema,
            """query Q($n: String) { users(filter: {name: $n, required: ""}) { id } }""",
            0,
            Path("users"),
            "filter");

        await Assert.That(edited).DoesNotContain("$n");
        await Assert.That(edited).Contains("$filter: UserFilter");
    }

    /// <summary>A variable declared ahead of the field that will read it is work in progress, and stays.</summary>
    [Test]
    public async Task AVariableNotYetReadIsLeftDeclared() =>
        await Assert.That(Toggle("query Q($later: Int) { viewer { name id } }", "viewer", "id"))
            .IsEqualTo("query Q($later: Int) { viewer { name } }");

    /// <summary>One still read elsewhere stays too, here by a fragment the operation spreads.</summary>
    [Test]
    public async Task AVariableStillReadByAFragmentIsLeftDeclared() =>
        await Assert.That(Toggle(
                """
                query Q($first: Int) { viewer { friends(first: $first) { edges { node { id } } } ...F } }
                fragment F on User { friends(first: $first) { edges { node { id } } } }
                """,
                "viewer", "friends"))
            .IsEqualTo(
                """
                query Q($first: Int) { viewer { ...F } }
                fragment F on User { friends(first: $first) { edges { node { id } } } }
                """);

    // ---- Variables document ----

    string? VariablesAfter(string before, string after, string variables) =>
        QueryBuilder.VariablesEdit(schema, before, after, 0)?.Invoke(variables);

    // The literal the argument held is the value the variable goes in with.
    [Test]
    public async Task AVariableTheEditDeclaresGoesIntoTheVariables()
    {
        var before = """query Q { user(id: "7") { id } }""";
        var after = QueryBuilder.ToggleVariable(schema, before, 0, Path("user"), "id")!;
        await Assert.That(VariablesAfter(before, after, "")).IsEqualTo(
            """
            {
              "id": "7"
            }
            """.ReplaceLineEndings("\n"));
    }

    [Test]
    public async Task AVariableTheEditDropsComesOutOfTheVariables()
    {
        var before = """query Q($id: ID! = "7") { user(id: $id) { id } }""";
        var after = QueryBuilder.ToggleVariable(schema, before, 0, Path("user"), "id")!;
        await Assert.That(VariablesAfter(before, after, """{"id": "9", "other": 1}"""))
            .IsEqualTo(
                """
                {
                  "other": 1
                }
                """.ReplaceLineEndings("\n"));
    }

    // A value somebody typed is kept, and a document that is not JSON is left alone.
    [Test]
    public async Task TheVariablesKeepAValueAlreadyThere()
    {
        var before = """query Q { user(id: "7") { id } }""";
        var after = QueryBuilder.ToggleVariable(schema, before, 0, Path("user"), "id")!;
        await Assert.That(VariablesAfter(before, after, """{"id": "9"}""")).Contains("\"9\"");
        await Assert.That(VariablesAfter(before, after, "{ not json")).IsNull();
    }

    // The tab's variables document is shared by every operation in it. A variable one operation stops
    // declaring stays while another still reads it.
    [Test]
    public async Task AVariableAnotherOperationDeclaresStaysInTheVariables()
    {
        var before = """
            query A($id: ID!) { user(id: $id) { id } }
            query B($id: ID!) { user(id: $id) { name } }
            """;
        var after = QueryBuilder.ToggleVariable(schema, before, 0, Path("user"), "id")!;
        await Assert.That(after).Contains("query B($id: ID!)");
        await Assert.That(QueryBuilder.VariablesEdit(schema, before, after, 0)?.Invoke("""{"id": "9"}""") ?? """{"id": "9"}""")
            .Contains("\"9\"");
    }

    [Test]
    public async Task AVariableNoOperationDeclaresComesOutWithTwoOperations()
    {
        var before = """
            query A($id: ID!) { user(id: $id) { id } }
            query B { version }
            """;
        var after = QueryBuilder.ToggleVariable(schema, before, 0, Path("user"), "id")!;
        await Assert.That(QueryBuilder.VariablesEdit(schema, before, after, 0)?.Invoke("""{"id": "9", "other": 1}"""))
            .IsEqualTo(
                """
                {
                  "other": 1
                }
                """.ReplaceLineEndings("\n"));
    }

    // Unchecking an operation's last field takes the operation out, which moves the next one into its
    // place. That one's variables are not the edit's to add: only what the removed one declared goes.
    [Test]
    public async Task RemovingAnOperationComparesAgainstNothingRatherThanTheNextOne()
    {
        var before = """
            query A($id: ID!) { user(id: $id) { id } }
            query B($first: Int) { users(first: $first) { id } }
            """;
        var after = QueryBuilder.ToggleSelection(schema, before, 0, Path("user"))!;
        await Assert.That(after).DoesNotContain("query A");
        await Assert.That(QueryBuilder.VariablesEdit(schema, before, after, 0)?.Invoke("""{"id": "9"}"""))
            .IsEqualTo("{}");
    }

    // Removing an operation keeps a variable the next one still reads.
    [Test]
    public async Task RemovingAnOperationKeepsAVariableAnotherDeclares()
    {
        var before = """
            query A($id: ID!) { user(id: $id) { id } }
            query B { version }
            query C($id: ID!) { user(id: $id) { name } }
            """;
        var after = QueryBuilder.ToggleSelection(schema, before, 0, Path("user"))!;
        await Assert.That(QueryBuilder.VariablesEdit(schema, before, after, 0)?.Invoke("""{"id": "9"}""") ?? """{"id": "9"}""")
            .Contains("\"9\"");
    }

    [Test]
    public async Task AnEditThatDeclaresNothingLeavesTheVariablesAlone() =>
        await Assert.That(QueryBuilder.VariablesEdit(schema, "query Q { version }", "query Q { version user(id: \"1\") { id } }", 0)).IsNull();

    // ---- Operations ----

    // The welcome text is comments only, which parses as a document with nothing in it. The new
    // operation goes after it, and the comments stay as written.
    [Test]
    public async Task AddsAnOperationAfterTheWelcomeText() =>
        await Assert.That(QueryBuilder.AddOperation(schema, "# Welcome\n#\n# Type a query.\n\n", OperationType.Query, "version"))
            .IsEqualTo(
                """
                # Welcome
                #
                # Type a query.

                query MyQuery {
                  version
                }

                """);

    [Test]
    public async Task AddsAnOperationToABlankDocument() =>
        await Assert.That(QueryBuilder.AddOperation(schema, "", OperationType.Mutation, "rename"))
            .IsEqualTo(
                """
                mutation MyMutation {
                  rename(id: null, name: "") {
                    id
                  }
                }

                """);

    [Test]
    public async Task NumbersANewOperationPastTheNamesTaken() =>
        await Assert.That(QueryBuilder.AddOperation(schema, "query MyQuery { version }", OperationType.Query, "viewer"))
            .IsEqualTo(
                """
                query MyQuery { version }

                query MyQuery2 {
                  viewer {
                    id
                  }
                }

                """);

    [Test]
    public async Task AddsNothingForARootTheSchemaLacks() =>
        await Assert.That(QueryBuilder.AddOperation(schema, "", OperationType.Subscription, "version")).IsNull();

    [Test]
    [Arguments("query Q { version }", "R", "query R { version }")]
    [Arguments("query Q { version }", "", "query { version }")]
    [Arguments("query Q($a: Int) { version }", " ", "query ($a: Int) { version }")]
    [Arguments("query { version }", "R", "query R { version }")]
    [Arguments("{ version }", "R", "query R { version }")]
    [Arguments("mutation($a: Int) { rename(id: \"\", name: \"\") { id } }", "M", "mutation M($a: Int) { rename(id: \"\", name: \"\") { id } }")]
    public async Task RenamesAnOperation(string text, string name, string expected) =>
        await Assert.That(QueryBuilder.RenameOperation(text, 0, name)).IsEqualTo(expected);

    // A half-typed name leaves the document alone rather than breaking it.
    [Test]
    [Arguments("2fast")]
    [Arguments("my-query")]
    [Arguments("Q")]
    public async Task IgnoresANameThatChangesNothingOrIsNotOne(string name) =>
        await Assert.That(QueryBuilder.RenameOperation("query Q { version }", 0, name)).IsNull();

    [Test]
    public async Task RemovesAnOperationFromBetweenTwoOthers() =>
        await Assert.That(QueryBuilder.RemoveOperation(
                """
                query A { version }

                query B { version }

                query C { version }

                """,
                1))
            .IsEqualTo(
                """
                query A { version }

                query C { version }

                """);

    [Test]
    public async Task RemovesTheLastOperationWithTheBlankLineBeforeIt() =>
        await Assert.That(QueryBuilder.RemoveOperation(
                """
                # notes
                query A { version }

                query B { version }
                """,
                1))
            .IsEqualTo(
                """
                # notes
                query A { version }

                """);

    [Test]
    public async Task KeepsTheCommentsAboveARemovedOperation() =>
        await Assert.That(QueryBuilder.RemoveOperation("# Welcome\n\nquery A { version }\n", 0))
            .IsEqualTo("# Welcome\n");

    // ---- What it builds is valid ----

    // Everything the builder can put in validates: each root field, each with a placeholder for every
    // argument it takes, and each input object argument with every one of its fields filled in. All but
    // a required ID, whose placeholder is null for the editor to mark, as no value of one can be guessed.
    [Test]
    public async Task EverythingItAddsValidatesButARequiredId()
    {
        var validator = new SchemaValidator(schema);
        foreach (var field in schema.Find(schema.QueryTypeName)!.Fields!)
        {
            var text = QueryBuilder.AddOperation(schema, "", OperationType.Query, field.Name)!;
            text = FillArguments(text, [field.Name], field);
            await AssertValid(validator, text);
        }

        // And a level down, where every member of a type comes in beside the others.
        var nested = QueryBuilder.AddOperation(schema, "", OperationType.Query, "viewer")!;
        foreach (var field in schema.Find("User")!.Fields!)
        {
            if (QueryBuilder.Field(ViewerSet(nested), field.Name) is null)
            {
                nested = Toggle(nested, "viewer", field.Name)!;
            }

            nested = FillArguments(nested, ["viewer", field.Name], field);
        }

        await AssertValid(validator, nested);
    }

    static GraphQLSelectionSet? ViewerSet(string text) =>
        QueryBuilder.Field(DocumentInfo.Parse(text).OperationNode(null)!.SelectionSet, "viewer")?.SelectionSet;

    // Set rather than toggled: a required argument is already there, and a toggle would take it out.
    string FillArguments(string text, string[] path, IntrospectionField field)
    {
        foreach (var argument in field.Args)
        {
            text = QueryBuilder.SetArgument(schema, text, 0, Path(path), [argument.Name], QueryBuilder.DefaultValue(schema, argument.Type)) ?? text;
            if (schema.Find(argument.Type.Unwrap().Name) is not {Kind: "INPUT_OBJECT"} input)
            {
                continue;
            }

            foreach (var inputField in input.InputFields!)
            {
                text = QueryBuilder.SetArgument(schema, text, 0, Path(path), [argument.Name, inputField.Name], QueryBuilder.DefaultValue(schema, inputField.Type)) ?? text;
            }
        }

        return text;
    }

    static async Task AssertValid(SchemaValidator validator, string text)
    {
        var errors = validator.Validate(DocumentInfo.Parse(text))
            .Where(_ => _.IsError &&
                        _.Message != "Expected value of type \"ID!\", found null.")
            .Select(_ => _.Message)
            .ToList();

        await Assert.That(errors).IsEmpty().Because(text);
    }
}
