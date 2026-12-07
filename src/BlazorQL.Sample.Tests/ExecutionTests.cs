/// <summary>
/// The core loop against the in-browser schema: schema-aware completion and validation from the
/// language worker, execution through the local GraphQL.NET fetcher, and subscription streaming —
/// all with no server anywhere.
/// </summary>
[Category("Browser")]
public class ExecutionTests :
    BrowserFixture
{
    [Test]
    public async Task CompletionOffersSchemaFields()
    {
        var page = await NewPageAsync();
        await page.GoToAppAsync(BaseUrl);

        await page.SetEditorValueAsync("{ ");
        var suggestions = await page.SuggestAsync();

        await Assert.That(suggestions).Contains("test").And.Contains("person").And.Contains("hasArgs");
    }

    [Test]
    public async Task ValidationFlagsAnUnknownField()
    {
        var page = await NewPageAsync();
        await page.GoToAppAsync(BaseUrl);

        await page.SetEditorValueAsync("{ nope }");
        await page.WaitForFunctionAsync(
            """
            () => monaco.editor
                    .getModelMarkers({})
                    .some(_ => _.message.includes('Cannot query field'))
            """,
            null,
            new() {Timeout = 30_000});
    }

    [Test]
    public async Task ExecutesAQuery()
    {
        var page = await NewPageAsync();
        await page.GoToAppAsync(BaseUrl);

        await page.SetEditorValueAsync("{ id isTest image }");
        await page.ClickAsync("[data-testid='execute']");

        await page.WaitForFunctionAsync(
            """
            () => monaco.editor
                    .getModels()
                    .some(_ => _.uri.path.includes('response') &&
                               _.getValue().includes('abc123'))
            """,
            null,
            new() {Timeout = 30_000});

        await Assert.That(ConsoleErrors()).IsEmpty();
    }

    /// <summary>
    /// An operation the validator marks errors in is one the server is likely to refuse, so the run
    /// asks first. Cancel sends nothing; Run anyway sends it, and the server's own error is the
    /// response.
    /// </summary>
    [Test]
    public async Task AnOperationWithErrorsRunsOnlyOnceConfirmed()
    {
        var page = await NewPageAsync();
        await page.GoToAppAsync(BaseUrl);

        await page.SetEditorValueAsync("{ nope }");
        // The marker is what says the schema has loaded, and so that the run can check against it.
        await page.WaitForFunctionAsync(
            """
            () => monaco.editor
                    .getModelMarkers({})
                    .some(_ => _.message.includes('Cannot query field'))
            """,
            null,
            new() {Timeout = 30_000});

        await page.ClickAsync("[data-testid='execute']");
        var list = await page.WaitForSelectorAsync("[data-testid='run-errors-list']", 10);
        await Assert.That(await list!.TextContentAsync()).Contains("1:3").And.Contains("Cannot query field \"nope\"");

        await page.ClickAsync("[data-testid='run-errors-cancel']");
        await page.WaitForSelectorAsync(
            "[data-testid='run-errors-dialog']",
            new()
            {
                State = WaitForSelectorState.Detached,
                Timeout = 10_000
            });
        // A run leaves its status in the footer; a cancelled one never started.
        await Assert.That(await page.Locator("[data-testid='status-line']").CountAsync()).IsEqualTo(0);
        await Assert.That(await page.GetModelValueAsync("response")).DoesNotContain("nope");

        await page.ClickAsync("[data-testid='execute']");
        await page.ClickAsync("[data-testid='run-errors-confirm']");
        await page.WaitForFunctionAsync(
            """
            () => monaco.editor
                    .getModels()
                    .some(_ => _.uri.path.includes('response') &&
                               _.getValue().includes('Cannot query field'))
            """,
            null,
            new() {Timeout = 30_000});

        await Assert.That(await page.Locator("[data-testid='run-errors-dialog']").CountAsync()).IsEqualTo(0);
        await Assert.That(ConsoleErrors()).IsEmpty();
    }

    /// <summary>
    /// The response editor is read-only, and the IDE already holds every text it writes there. A
    /// content-change handler on it had BlazorMonaco stringify each change, the whole response
    /// included, and send it to .NET to be ignored: megabytes per run, per streamed part and per
    /// tab switch. With no handler there is no listener, and the response actions still appear.
    /// </summary>
    [Test]
    public async Task AResponseIsNotSentBackToDotNet()
    {
        var page = await NewPageAsync();
        await page.GoToAppAsync(BaseUrl);

        // Count the content events the response editor raises into .NET, through the reference
        // BlazorMonaco holds for it.
        await page.EvaluateAsync(
            """
            () => {
                window.responseContentEvents = 0;
                const holder = blazorMonaco.editors.find(_ => _.editor.getModel()?.uri.path.includes('response'));
                const original = holder.dotnetRef.invokeMethodAsync.bind(holder.dotnetRef);
                holder.dotnetRef.invokeMethodAsync = (method, eventName, ...rest) => {
                    if (eventName === 'OnDidChangeModelContent') {
                        window.responseContentEvents++;
                    }
                    return original(method, eventName, ...rest);
                };
            }
            """);

        await page.SetEditorValueAsync("{ id isTest image }");
        await page.ClickAsync("[data-testid='execute']");
        await page.WaitForSelectorAsync("[data-testid='response-copy']", new() {Timeout = 30_000});

        await Assert.That(await page.GetModelValueAsync("response")).Contains("abc123");
        await Assert.That(await page.EvaluateAsync<int>("() => window.responseContentEvents")).IsEqualTo(0);
        await Assert.That(ConsoleErrors()).IsEmpty();
    }

    [Test]
    public async Task StreamsASubscription()
    {
        var page = await NewPageAsync();
        await page.GoToAppAsync(BaseUrl);

        await page.SetEditorValueAsync("subscription { message(delay: 50) }");
        await page.ClickAsync("[data-testid='execute']");

        // The last of the five greetings; each event replaced the response on its way through.
        await page.WaitForFunctionAsync(
            """
            () => monaco.editor
                    .getModels()
                    .some(_ => _.uri.path.includes('response') &&
                               _.getValue().includes('Zdravo'))
            """,
            null,
            new() {Timeout = 30_000});
    }

    [Test]
    public async Task ResolvesDeferrableFields()
    {
        var page = await NewPageAsync();
        await page.GoToAppAsync(BaseUrl);

        // GraphQL.NET has no incremental delivery, so no @defer here: both fields arrive in the
        // one response document, the slow one after its resolver's delay.
        await page.SetEditorValueAsync("query { deferrable { normalString deferredString(delay: 100) } }");
        await page.ClickAsync("[data-testid='execute']");

        await page.WaitForFunctionAsync(
            """
            () => monaco.editor
                    .getModels()
                    .some(_ => {
                        if (!_.uri.path.includes('response')) {
                            return false;
                        }
                        const text = _.getValue();
                        return text.includes('Nice') && text.includes('longer than I thought');
                    })
            """,
            null,
            new() {Timeout = 30_000});

        await Assert.That(ConsoleErrors()).IsEmpty();
    }

    /// <summary>
    /// The variables pane describes the operation that will run, not whichever one happens to be
    /// written first. With several in the document that is the picker's (or the caret's) choice.
    /// </summary>
    [Test]
    public async Task VariablesAreCheckedAgainstThePickedOperation()
    {
        var page = await NewPageAsync();
        await page.GoToAppAsync(BaseUrl);

        await page.SetEditorValueAsync(
            """
            query A($a: Int) { hasArgs(int: $a) }
            query B($b: String) { hasArgs(string: $b) }
            """);
        await page.SetModelValueAsync("variables", """{"b": "text"}""");

        // A declares no $b, and A is what an untouched document runs.
        await page.WaitForFunctionAsync(
            """
            () => monaco.editor
                    .getModelMarkers({owner: 'blazorql-variables'})
                    .some(_ => _.message.includes('$b is not declared'))
            """,
            null,
            new() {Timeout = 30_000});

        await page.ClickAsync("[data-testid='execute']");
        await page.ClickAsync("[data-testid='operation-picker'] >> text=B");

        // B declares it, so the pane has nothing left to say.
        await page.WaitForFunctionAsync(
            "() => monaco.editor.getModelMarkers({owner: 'blazorql-variables'}).length === 0",
            null,
            new() {Timeout = 30_000});
    }

    /// <summary>
    /// Ctrl-Enter runs the operation at the caret, which settles the question the picker was
    /// asking. Leaving it open let a click on one of its entries start a second run alongside the
    /// first, and the first run's unwinding then tore down the second's.
    /// </summary>
    [Test]
    public async Task RunningFromTheKeyboardClosesTheOperationPicker()
    {
        var page = await NewPageAsync();
        await page.GoToAppAsync(BaseUrl);

        await page.SetEditorValueAsync(
            """
            query First { id }
            query Second { isTest }
            """);

        await page.ClickAsync("[data-testid='execute']");
        await page.WaitForSelectorAsync("[data-testid='operation-picker']", 10);

        // The binding belongs to the editor, so the editor has to have the keys. The caret is at
        // the end of the document, so this runs Second.
        await page.EvaluateAsync("() => monaco.editor.getEditors()[0].focus()");
        await page.Keyboard.PressAsync("Control+Enter");

        await page.WaitForSelectorAsync(
            "[data-testid='operation-picker']",
            new()
            {
                State = WaitForSelectorState.Detached,
                Timeout = 10_000
            });

        await page.WaitForFunctionAsync(
            """
            () => monaco.editor
                    .getModels()
                    .some(_ => _.uri.path.includes('response') &&
                               _.getValue().includes('isTest'))
            """,
            null,
            new() {Timeout = 30_000});
    }

    /// <summary>
    /// Leaving a tab while a subscription streams: the run is stopped, but its "stopped · N ms"
    /// belongs to the tab that is no longer in front, and LoadActiveTab has already cleared the
    /// footer for the new one.
    /// </summary>
    /// <summary>
    /// The IDE holds each tab's response already, so a switch of tabs has no reason to read the
    /// outgoing one back out of the editor, or to hand the incoming one over as a JSON-escaped
    /// string: a large response paid both on every switch. Each tab still shows its own response.
    /// </summary>
    [Test]
    public async Task SwitchingTabsDoesNotRoundTripTheResponse()
    {
        var page = await NewPageAsync();
        await page.GoToAppAsync(BaseUrl);

        await page.SetEditorValueAsync("{ id }");
        await page.ClickAsync("[data-testid='execute']");
        await page.WaitForFunctionAsync(
            "() => monaco.editor.getModels().some(_ => _.uri.path.includes('response') && _.getValue().includes('abc123'))",
            null,
            new() {Timeout = 30_000});

        await page.ClickAsync("[data-testid='tab-add']");
        await page.SetEditorValueAsync("{ isTest }");
        await page.ClickAsync("[data-testid='execute']");
        await page.WaitForFunctionAsync(
            "() => monaco.editor.getModels().some(_ => _.uri.path.includes('response') && _.getValue().includes('isTest'))",
            null,
            new() {Timeout = 30_000});

        // Count every read and write made through the response editor from here on. On the editor
        // instance, which BlazorMonaco's interop functions call through: those functions
        // themselves cannot be swapped, because Blazor caches each one it has resolved.
        await page.EvaluateAsync(
            """
            () => {
                window.responseEditorCalls = 0;
                const editor = blazorMonaco.editors.find(_ => _.editor.getModel()?.uri.path.includes('response')).editor;
                for (const name of ['getValue', 'setValue']) {
                    const original = editor[name].bind(editor);
                    editor[name] = (...args) => {
                        window.responseEditorCalls++;
                        return original(...args);
                    };
                }
            }
            """);

        var tabs = page.Locator(".blazorql-tab-button");
        await tabs.Nth(0).ClickAsync();
        await page.WaitForFunctionAsync(
            "() => monaco.editor.getModels().some(_ => _.uri.path.includes('response') && _.getValue().includes('abc123'))",
            null,
            new() {Timeout = 10_000});
        await tabs.Nth(1).ClickAsync();
        await page.WaitForFunctionAsync(
            "() => monaco.editor.getModels().some(_ => _.uri.path.includes('response') && _.getValue().includes('isTest') && !_.getValue().includes('abc123'))",
            null,
            new() {Timeout = 10_000});

        await Assert.That(await page.EvaluateAsync<int>("() => window.responseEditorCalls")).IsEqualTo(0);
        await Assert.That(ConsoleErrors()).IsEmpty();
    }

    [Test]
    public async Task ARunAbandonedByASwitchOfTabsLeavesNoStatusBehind()
    {
        var page = await NewPageAsync();
        await page.GoToAppAsync(BaseUrl);

        await page.SetEditorValueAsync("subscription { message(delay: 600) }");
        await page.ClickAsync("[data-testid='execute']");
        await page.WaitForSelectorAsync("[data-testid='spinner']", 10);

        // A fresh tab, while the subscription is still streaming into the old one.
        await page.ClickAsync("[data-testid='tab-add']");
        await page.WaitForSelectorAsync("[data-testid='status-line']", new() {State = WaitForSelectorState.Detached});

        // Long enough for every event of the abandoned subscription to have come and gone.
        await page.WaitForTimeoutAsync(4000);

        await Assert.That(await page.QuerySelectorAsync("[data-testid='status-line']")).IsNull();
    }
}
